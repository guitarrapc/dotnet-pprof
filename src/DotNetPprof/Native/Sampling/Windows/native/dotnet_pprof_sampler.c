// The sampling loop of the Windows CPU sampler (WindowsCpuSource.cs). It is native because it must run on while the
// .NET runtime stops every managed thread for a GC: a managed loop would never see the GC's own work, and one that a
// GC stops while it holds a suspended thread would deadlock with it (the GC waits for that thread, the loop for the GC).
//
// For each thread that is on a CPU at this moment: suspend it, read its registers, copy its stack, resume it. The stack
// is walked later, in C#, from the copy. Between suspend and resume there are system calls on the target and nothing
// else: no lock, no allocation, no loader, no runtime, so nothing can wait for the thread that is suspended.
// ReadProcessMemory instead of a plain copy: it fails, where a copy would crash the app, if the stack is gone.
//
// No C runtime and no Windows headers: the few declarations are below, and scripts/build-native-windows.sh compiles it
// with clang on any OS.

typedef unsigned char u8;
typedef unsigned int u32;
typedef unsigned long long u64;
typedef long long i64;
typedef void *HANDLE;

#define WINAPI __stdcall
#define IMPORT __declspec(dllimport)
#define EXPORT __declspec(dllexport)

IMPORT u32 WINAPI SuspendThread(HANDLE);
IMPORT u32 WINAPI ResumeThread(HANDLE);
IMPORT int WINAPI GetThreadContext(HANDLE, void *);
IMPORT int WINAPI ReadProcessMemory(HANDLE, const void *, void *, u64, u64 *);
IMPORT int WINAPI QueryThreadCycleTime(HANDLE, u64 *);
IMPORT int WINAPI QueryPerformanceCounter(i64 *);
IMPORT u64 WINAPI VirtualQuery(const void *, void *, u64);
IMPORT HANDLE WINAPI CreateWaitableTimerExW(void *, const void *, u32, u32);
IMPORT int WINAPI SetWaitableTimer(HANDLE, const i64 *, int, void *, void *, int);
IMPORT u32 WINAPI WaitForMultipleObjects(u32, const HANDLE *, int, u32);
IMPORT u32 WINAPI WaitForSingleObject(HANDLE, u32);
IMPORT int WINAPI CloseHandle(HANDLE);
IMPORT int WINAPI SetEvent(HANDLE);
IMPORT int WINAPI SetThreadPriority(HANDLE, int);
IMPORT u32 WINAPI GetLastError(void);
IMPORT int WINAPI GetSystemTimes(u64 *idle, u64 *kernel, u64 *user);

#define CURRENT_PROCESS ((HANDLE)(i64)-1)
#define CURRENT_THREAD ((HANDLE)(i64)-2)
#define THREAD_PRIORITY_TIME_CRITICAL 15
#define CREATE_WAITABLE_TIMER_HIGH_RESOLUTION 2
#define TIMER_ALL_ACCESS 0x1F0003

#if defined(_M_X64)
#define CONTEXT_SIZE 1232
#define CONTEXT_FLAGS_OFFSET 0x30
#define CONTEXT_WANTED 0x100003 // control and integer registers
#define CONTEXT_REGS 0x78       // Rax .. R15, Rip: 17 values
#define REG_COUNT 17
#define REG_SP 4
#else
#error only x64 for now
#endif

typedef struct { u64 base, allocation_base; u32 allocation_protect, partition; u64 size; u32 state, protect, type, pad; } MemoryInfo;

// A slot of the thread table. The managed side fills it and then sets state to SLOT_LIVE; to take it back it sets
// SLOT_RETIRE and waits for SLOT_FREE, after which this code does not touch the handle any more.
enum { SLOT_FREE = 0, SLOT_LIVE = 1, SLOT_RETIRE = 2 };
typedef struct
{
    HANDLE thread;
    volatile u32 state;
    u32 tid;
    u64 stack_low, stack_high; // found at the first sample
    u64 seen_cycles;           // at the last tick
    u64 sampled_cycles;        // up to the last sample
    u64 resumed_cycles;        // at the sample of the tick before, or 0
} Slot;

// Followed by the copied stack, from the stack pointer up.
typedef struct
{
    u32 size; // of the whole record, a multiple of 8; WRAP: the rest of the buffer is unused
    u32 tid;
    i64 time;
    u64 cycles; // of the thread since its sample before
    u32 stack_bytes;
    u32 flags;
    u64 regs[REG_COUNT];
} Record;
enum { WRAP = 0xFFFFFFFFu };
enum { STACK_CUT = 1, STACK_UNREADABLE = 2 };

typedef struct
{
    // Set by the managed side before the start.
    HANDLE stop;         // manual-reset event
    HANDLE data;         // auto-reset event: set when the buffer is half full
    Slot *slots;
    u8 *ring;
    u64 ring_size;       // a power of two
    i64 period;          // 100 ns units
    u32 max_stack;
    volatile u32 slot_count;
    volatile u32 reset;  // set to 1: the CPU time counts from now (the window of the recording opens)
    u32 pad;
    // The ring: bytes written and read, ever growing.
    volatile u64 written, read;
    // Which thread is suspended. Whoever takes the handle out (this loop, or the watcher) resumes the thread: once.
    HANDLE volatile held;
    volatile u64 holds;  // counts the suspensions, for the watcher to tell one from the next
    // What happened.
    volatile u64 ticks, samples, lost, failed, rescued, off_cpu;
    // QueryPerformanceCounter ticks from when a thread has stopped until it is resumed, and before that, until it has
    // stopped: a thread that lost its core at that moment stops when it gets one again, and is not held up by us.
    volatile u64 held_total, held_max, wait_total, wait_max;
    volatile u64 busy;                 // ticks of the clock spent outside the wait
    volatile u64 crowded_ticks;
} Sampler;

static HANDLE take(HANDLE volatile *held) { return __atomic_exchange_n(held, (HANDLE)0, __ATOMIC_SEQ_CST); }

// 0 when the watcher has resumed the thread already.
static int resume(Sampler *s)
{
    HANDLE thread = take(&s->held);
    if (thread) ResumeThread(thread);
    return thread != 0;
}

static void longest(volatile u64 *max, volatile u64 *total, u64 ticks)
{
    *total += ticks;
    if (ticks > *max) *max = ticks;
}

// The window. Returns 0 when the thread could not be stopped or read (it is ending).
static int capture(Sampler *s, Slot *slot, u8 *context, u8 *stack, u32 *stack_bytes, u32 *flags)
{
    i64 t0, t1, t2;
    u64 low = slot->stack_low, high = slot->stack_high, got = 0;
    int ok;
    *(u32 *)(context + CONTEXT_FLAGS_OFFSET) = CONTEXT_WANTED;
    *stack_bytes = 0;
    *flags = 0;
    QueryPerformanceCounter(&t0);
    if (SuspendThread(slot->thread) == 0xFFFFFFFFu) return 0;
    __atomic_store_n(&s->holds, s->holds + 1, __ATOMIC_SEQ_CST);
    __atomic_store_n(&s->held, slot->thread, __ATOMIC_SEQ_CST);
    // It returns when the thread has really stopped: SuspendThread only asks for it.
    ok = GetThreadContext(slot->thread, context);
    QueryPerformanceCounter(&t1);
    if (ok)
    {
        u64 sp = ((u64 *)(context + CONTEXT_REGS))[REG_SP];
        if (sp >= low && sp < high)
        {
            u64 want = high - sp;
            if (want > s->max_stack) { want = s->max_stack; *flags |= STACK_CUT; }
            if (!ReadProcessMemory(CURRENT_PROCESS, (const void *)sp, stack, want, &got)) { got = 0; *flags |= STACK_UNREADABLE; }
            *stack_bytes = (u32)got;
        }
    }
    if (!resume(s)) ok = 0; // it ran on while its stack was read
    QueryPerformanceCounter(&t2);
    longest(&s->wait_max, &s->wait_total, (u64)(t1 - t0));
    longest(&s->held_max, &s->held_total, (u64)(t2 - t1));
    return ok;
}

// Where the stack of the thread is: the committed memory around its stack pointer, up to its base. VirtualQuery gives
// one stretch of pages with the same protection at a time, and a stack can have several.
static int find_stack(Slot *slot, u64 sp)
{
    MemoryInfo info;
    if (VirtualQuery((const void *)sp, &info, sizeof info) == 0 || info.state != 0x1000) return 0;
    slot->stack_low = info.allocation_base;
    slot->stack_high = info.base + info.size;
    while (VirtualQuery((const void *)slot->stack_high, &info, sizeof info) != 0 && info.state == 0x1000 && info.allocation_base == slot->stack_low)
        slot->stack_high = info.base + info.size;
    return 1;
}

static u8 *reserve(Sampler *s, u64 bytes)
{
    u64 written = s->written, read = __atomic_load_n(&s->read, __ATOMIC_ACQUIRE);
    u64 at = written & (s->ring_size - 1), rest = s->ring_size - at;
    if (rest < bytes)
    {
        if (written + rest + bytes - read > s->ring_size) return 0;
        *(u32 *)(s->ring + at) = WRAP;
        __atomic_store_n(&s->written, written + rest, __ATOMIC_RELEASE);
        return s->ring;
    }
    return written + bytes - read > s->ring_size ? 0 : s->ring + at;
}

static void sample(Sampler *s, Slot *slot, u64 cycles, u8 *context)
{
    // The room is there before the thread is stopped, and the stack is copied straight into it.
    Record *record = (Record *)reserve(s, sizeof(Record) + s->max_stack);
    u32 i, attempt;
    if (!record) { s->lost++; return; } // the CPU time goes to the next sample of the thread
    for (attempt = 0; attempt < 2; attempt++)
    {
        u64 *regs = (u64 *)(context + CONTEXT_REGS);
        if (!capture(s, slot, context, (u8 *)(record + 1), &record->stack_bytes, &record->flags)) { s->failed++; return; }
        // The first sample of a thread, or one that runs on another stack now (a fiber).
        if (regs[REG_SP] >= slot->stack_low && regs[REG_SP] < slot->stack_high) break;
        if (!find_stack(slot, regs[REG_SP])) break;
    }
    QueryPerformanceCounter(&record->time);
    record->tid = slot->tid;
    record->cycles = cycles - slot->sampled_cycles;
    slot->sampled_cycles = cycles;
    for (i = 0; i < REG_COUNT; i++) record->regs[i] = ((u64 *)(context + CONTEXT_REGS))[i];
    record->size = (u32)((sizeof(Record) + record->stack_bytes + 7) & ~7ull);
    __atomic_store_n(&s->written, s->written + record->size, __ATOMIC_RELEASE);
    s->samples++;
}

// A crowded machine: more threads want to run than there are cores. A thread that is stopped loses its core, and there
// another one takes it: the stopped thread waits for its next turn, 15 ms or more, with the locks it holds. Every
// millisecond that halved the speed of such an app (measured: 40 busy threads of 226 on 4 cores), and every 10 ms it
// showed no effect. So there only every tenth tick takes samples. Their values are CPU time, so they stay right: there
// are fewer of them.
#define CROWDED_TURNS 10
#define RAN_ON_CYCLES 200000 // less than 0.1 ms: what being stopped takes itself
typedef struct
{
    u64 idle, all;       // of the machine, at the last decision
    u32 stopped, waited; // since then: threads stopped by a sample, and those that had not run on at the next tick
    int crowded;
    u32 turn;
} Crowd;

static void judge(Crowd *c)
{
    u64 idle, kernel, user, idles, alls;
    if (c->stopped < 20 || !GetSystemTimes(&idle, &kernel, &user)) return;
    idles = idle - c->idle;
    alls = kernel + user - c->all; // the kernel's time has the idle time in it
    if (alls < 500000 * 2) return; // the counters go on every 15.6 ms: at least 100 ms of all cores together
    // Waiting for a core, and not for something else: hardly a core is idle.
    c->crowded = idles * 20 < alls && c->waited * (c->crowded ? 10 : 5) > c->stopped;
    c->idle = idle;
    c->all = kernel + user;
    c->stopped = c->waited = 0;
}

// Runs until the stop event is set. 0, or the error of the call that failed.
EXPORT u32 dpp_sampler_run(Sampler *s)
{
    // GetThreadContext wants 16-byte alignment.
    u8 context[CONTEXT_SIZE] __attribute__((aligned(16)));
    HANDLE handles[2];
    u64 random = 0x9E3779B97F4A7C15ull;
    u32 result = 0;
    Crowd crowd = {0};
    HANDLE timer = CreateWaitableTimerExW(0, 0, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (!timer) return GetLastError();
    // The suspended thread must not wait for this one to get a core back.
    SetThreadPriority(CURRENT_THREAD, THREAD_PRIORITY_TIME_CRITICAL);
    handles[0] = s->stop;
    handles[1] = timer;
    for (;;)
    {
        i64 due, before, after;
        u32 i, count, woke, fresh;
        int look_only = 0;
        // Half to one and a half periods, so that the ticks do not run in step with work that repeats.
        random ^= random << 13; random ^= random >> 7; random ^= random << 17;
        due = -(s->period / 2 + (i64)(random % (u64)s->period));
        if (!SetWaitableTimer(timer, &due, 0, 0, 0, 0)) { result = GetLastError(); break; }
        woke = WaitForMultipleObjects(2, handles, 0, 0xFFFFFFFFu);
        if (woke != 1) { if (woke != 0) result = GetLastError(); break; }
        s->ticks++;
        if (crowd.crowded)
        {
            // One tick of ten takes samples, and the next one looks whether their threads run on.
            s->crowded_ticks++;
            crowd.turn = (crowd.turn + 1) % CROWDED_TURNS;
            look_only = crowd.turn == 1;
            if (crowd.turn > 1 && !__atomic_load_n(&s->reset, __ATOMIC_SEQ_CST)) continue;
        }
        QueryPerformanceCounter(&before);
        fresh = __atomic_exchange_n(&s->reset, 0, __ATOMIC_SEQ_CST);
        count = __atomic_load_n(&s->slot_count, __ATOMIC_ACQUIRE);
        for (i = 0; i < count; i++)
        {
            Slot *slot = &s->slots[i];
            u64 first, second;
            u32 state = __atomic_load_n(&slot->state, __ATOMIC_ACQUIRE);
            if (state == SLOT_RETIRE) { __atomic_store_n(&slot->state, SLOT_FREE, __ATOMIC_RELEASE); continue; }
            if (state != SLOT_LIVE || !QueryThreadCycleTime(slot->thread, &first)) continue;
            if (fresh) slot->seen_cycles = slot->sampled_cycles = first;
            if (slot->resumed_cycles)
            {
                crowd.stopped++;
                if (first - slot->resumed_cycles < RAN_ON_CYCLES) crowd.waited++;
                slot->resumed_cycles = 0;
            }
            if (look_only) continue;
            if (first == slot->seen_cycles) continue; // it has not run since the last tick
            slot->seen_cycles = first;
            // On a CPU at this moment? Then its cycles go on. A thread that ran and waits now would show its wait.
            if (!QueryThreadCycleTime(slot->thread, &second)) continue;
            if (second == first) { s->off_cpu++; continue; }
            sample(s, slot, second, context);
            slot->resumed_cycles = second;
        }
        judge(&crowd);
        if (s->written - s->read > s->ring_size / 2) SetEvent(s->data);
        QueryPerformanceCounter(&after);
        s->busy += (u64)(after - before);
    }
    CloseHandle(timer);
    return result;
}

// The watcher, on a thread of its own: no sample takes this long, so a thread that is still suspended after a whole
// round means that the loop above is stuck (another program's hook in one of its system calls, waiting for a lock that
// the suspended thread has). It resumes the thread, and the loop with it.
EXPORT u32 dpp_sampler_watch(Sampler *s, u32 milliseconds)
{
    u64 last = 0;
    HANDLE thread = 0;
    SetThreadPriority(CURRENT_THREAD, THREAD_PRIORITY_TIME_CRITICAL);
    while (WaitForSingleObject(s->stop, milliseconds) == 0x102)
    {
        HANDLE held = __atomic_load_n(&s->held, __ATOMIC_SEQ_CST);
        u64 holds = __atomic_load_n(&s->holds, __ATOMIC_SEQ_CST);
        if (held && thread == held && last == holds)
        {
            // Taken: the loop does not resume it any more. If it is the next suspension by now, that one ends early.
            HANDLE taken = take(&s->held);
            if (taken)
            {
                ResumeThread(taken);
                s->rescued++;
            }
        }
        thread = held;
        last = holds;
    }
    return 0;
}

EXPORT u32 dpp_sampler_size(void) { return sizeof(Sampler); }
