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
IMPORT u32 WINAPI SetThreadIdealProcessor(HANDLE, u32);
IMPORT u32 WINAPI GetLastError(void);
IMPORT int WINAPI QueryPerformanceFrequency(i64 *);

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
} Slot;

// Followed by the copied stack, from the stack pointer up.
typedef struct
{
    u32 size; // of the whole record, a multiple of 8; WRAP: the rest of the buffer is unused
    u32 tid;
    i64 time;
    u64 cycles; // of the thread, since its start
    i64 interval; // the mean time between two looks at this moment, in 100 ns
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
    u32 processors;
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

static void sample(Sampler *s, Slot *slot, u64 cycles, i64 interval, u8 *context)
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
    record->cycles = cycles;
    record->interval = interval;
    for (i = 0; i < REG_COUNT; i++) record->regs[i] = ((u64 *)(context + CONTEXT_REGS))[i];
    record->size = (u32)((sizeof(Record) + record->stack_bytes + 7) & ~7ull);
    __atomic_store_n(&s->written, s->written + record->size, __ATOMIC_RELEASE);
    s->samples++;
}

// How often to look. Two things make the time between two looks longer. The values are CPU time, so they stay right:
// there are only fewer of them.
//
// The loop itself: it runs before everything else, so with one busy thread per core it takes one of them its core. It may
// use a thirtieth of a core: with one busy thread that is a look every millisecond, with more it comes to 1000 to 2000
// samples a second of all threads together.
//
// A crowded machine, where more threads want to run than there are cores: a thread that is stopped loses its core, another
// one takes it, and the stopped thread waits for its next turn, 15 ms or more, with the locks it holds. Every millisecond
// that halved the speed of an app (measured: 226 threads on 4 cores), and every 10 ms it showed no effect. Such a machine
// is told by that: threads that were resumed a moment ago are not running.
#define LOOP_SHARE 30
#define CROWDED_SLOWER 10
#define CROWD_CHECK 8     // ticks from one check to the next
#define CHECKED 64
typedef struct
{
    int crowded;
    u32 looked, waiting;  // threads checked since the last decision, and those that were not running
    u32 turn, count;
    Slot *slots[CHECKED]; // sampled in this tick
} Crowd;

static void check_crowd(Crowd *c, i64 frequency)
{
    i64 start, now;
    u32 i;
    if (c->count == 0 || (!c->crowded && ++c->turn % CROWD_CHECK != 0)) return;
    // Time to get a core again if one is free.
    QueryPerformanceCounter(&start);
    do QueryPerformanceCounter(&now); while ((now - start) * 20000 < frequency); // 50 microseconds
    for (i = 0; i < c->count; i++)
    {
        u64 first, second;
        if (!QueryThreadCycleTime(c->slots[i]->thread, &first) || !QueryThreadCycleTime(c->slots[i]->thread, &second)) continue;
        c->looked++;
        if (first == second) c->waiting++;
    }
    if (c->looked < 16) return;
    // (One thread can be waiting because of this loop, which has its core: half of them on a machine with two.)
    c->crowded = c->waiting * 100 > c->looked * (c->crowded ? 40 : 60);
    c->looked = c->waiting = 0;
}

// Half to one and a half times the mean, so that the looks do not run in step with work that repeats.
static i64 random_time(u64 *random, i64 mean)
{
    *random ^= *random << 13; *random ^= *random >> 7; *random ^= *random << 17;
    return mean / 2 + (i64)(*random % (u64)mean);
}

// Runs until the stop event is set. 0, or the error of the call that failed.
EXPORT u32 dpp_sampler_run(Sampler *s)
{
    // GetThreadContext wants 16-byte alignment.
    u8 context[CONTEXT_SIZE] __attribute__((aligned(16)));
    HANDLE handles[2];
    u64 random = 0x9E3779B97F4A7C15ull;
    u32 result = 0;
    Crowd crowd;
    i64 frequency, busy = 0; // ticks of the clock per look, on average
    crowd.crowded = 0;
    crowd.looked = crowd.waiting = crowd.turn = crowd.count = 0;
    QueryPerformanceFrequency(&frequency);
    HANDLE timer = CreateWaitableTimerExW(0, 0, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (!timer) return GetLastError();
    // The suspended thread must not wait for this one to get a core back.
    SetThreadPriority(CURRENT_THREAD, THREAD_PRIORITY_TIME_CRITICAL);
    handles[0] = s->stop;
    handles[1] = timer;
    for (;;)
    {
        i64 due, before, after, spent, period = crowd.crowded ? s->period * CROWDED_SLOWER : s->period;
        i64 least = busy * 10000000 / frequency * LOOP_SHARE;
        u32 i, count, woke;
        u64 waited;
        if (period < least) period = least;
        due = -random_time(&random, period);
        // Every time on another core: where all are busy, the thread that has to make room is not always the same one.
        SetThreadIdealProcessor(CURRENT_THREAD, (u32)(s->ticks % s->processors));
        if (!SetWaitableTimer(timer, &due, 0, 0, 0, 0)) { result = GetLastError(); break; }
        woke = WaitForMultipleObjects(2, handles, 0, 0xFFFFFFFFu);
        if (woke != 1) { if (woke != 0) result = GetLastError(); break; }
        s->ticks++;
        if (crowd.crowded) s->crowded_ticks++;
        crowd.count = 0;
        QueryPerformanceCounter(&before);
        waited = s->wait_total;
        count = __atomic_load_n(&s->slot_count, __ATOMIC_ACQUIRE);
        for (i = 0; i < count; i++)
        {
            Slot *slot = &s->slots[i];
            u64 first, second;
            u32 state = __atomic_load_n(&slot->state, __ATOMIC_ACQUIRE);
            if (state == SLOT_RETIRE) { __atomic_store_n(&slot->state, SLOT_FREE, __ATOMIC_RELEASE); continue; }
            if (state != SLOT_LIVE || !QueryThreadCycleTime(slot->thread, &first)) continue;
            if (first == slot->seen_cycles) continue; // it has not run since the last tick
            slot->seen_cycles = first;
            // On a CPU at this moment? Then its cycles go on. A thread that ran and waits now would show its wait.
            if (!QueryThreadCycleTime(slot->thread, &second)) continue;
            if (second == first) { s->off_cpu++; continue; }
            sample(s, slot, second, period, context);
            if (crowd.count < CHECKED) crowd.slots[crowd.count++] = slot;
        }
        if (s->written - s->read > s->ring_size / 2) SetEvent(s->data);
        QueryPerformanceCounter(&after);
        s->busy += (u64)(after - before);
        // Without the waits for a thread to stop: the loop has no core meanwhile.
        spent = after - before - (i64)(s->wait_total - waited);
        busy += (spent - busy) / 16;
        check_crowd(&crowd, frequency);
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
