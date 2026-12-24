// The sampling loop of the Windows CPU sampler (WindowsCpuSource.cs). It is native because it must run on while the
// .NET runtime stops every managed thread for a GC: a managed loop would never see the GC's own work, and one that a
// GC stops while it holds a suspended thread would deadlock with it (the GC waits for that thread, the loop for the GC).
//
// For each thread that is on a CPU at this moment: suspend it, read its registers, copy its stack, resume it. The stack
// is walked later, in C#, from the copy. Between suspend and resume there are system calls on the target and nothing
// else: no lock is taken, no memory allocated, no runtime called, so nothing can wait for the thread that is suspended.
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
    u32 options;         // EXPERIMENT: 1 never at moments of its own, 2 always
    i64 cycles_per_ms;   // of QueryThreadCycleTime
    // LdrLockLoaderLock and LdrUnlockLoaderLock of ntdll.dll.
    int (WINAPI *lock_loader)(u32 flags, u32 *disposition, u64 *cookie);
    int (WINAPI *unlock_loader)(u32 flags, u64 cookie);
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
    volatile u64 woken;                // threads left out, as they had only just been woken
    volatile u64 exact;                // looks at a moment of their own
    volatile u64 clock;                // the least time that a timer takes, in 100 ns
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
static int capture(Sampler *s, Slot *slot, u8 *context, u8 *stack, u32 *stack_bytes, u32 *flags, i64 *stopped)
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
    *stopped = t1;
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

// ExitProcess ends every other thread first, and only then the thread that called it. If this loop ended right after it had
// suspended that thread, nobody would be left to resume it, and the process would stay for ever (2 of 1000 exits did). It
// has the loader lock while it ends the threads, so a thread is only suspended by who has that lock. The lock is only
// tried: this loop never waits for it, and leaves the sample out instead.
#define LOCK_TRY_ONLY 2
#define LOCK_TAKEN 1

static void sample(Sampler *s, Slot *slot, u64 cycles, i64 interval, u8 *context)
{
    // The room is there before the thread is stopped, and the stack is copied straight into it.
    Record *record = (Record *)reserve(s, sizeof(Record) + s->max_stack);
    u32 i, attempt;
    if (!record) { s->lost++; return; } // the CPU time goes to the next sample of the thread
    for (attempt = 0; attempt < 2; attempt++)
    {
        u64 *regs = (u64 *)(context + CONTEXT_REGS);
        u32 disposition = 0;
        u64 cookie = 0;
        int taken;
        if (s->lock_loader(LOCK_TRY_ONLY, &disposition, &cookie) < 0 || disposition != LOCK_TAKEN) { s->failed++; return; }
        taken = capture(s, slot, context, (u8 *)(record + 1), &record->stack_bytes, &record->flags, &record->time);
        s->unlock_loader(0, cookie);
        if (!taken) { s->failed++; return; }
        // The first sample of a thread, or one that runs on another stack now (a fiber).
        if (regs[REG_SP] >= slot->stack_low && regs[REG_SP] < slot->stack_high) break;
        if (!find_stack(slot, regs[REG_SP])) break;
    }
    record->tid = slot->tid;
    record->cycles = cycles;
    record->interval = interval;
    for (i = 0; i < REG_COUNT; i++) record->regs[i] = ((u64 *)(context + CONTEXT_REGS))[i];
    record->size = (u32)((sizeof(Record) + record->stack_bytes + 7) & ~7ull);
    __atomic_store_n(&s->written, s->written + record->size, __ATOMIC_RELEASE);
    s->samples++;
}

// The loop may use 1/120 of the machine: a thirtieth of a core with 4 cores, and at most a tenth of one. It runs before
// everything else, so where every core is busy some thread has to make room for it, and a thread that it stops can lose
// its core to another one and wait for its next turn. So with more to do the looks are further apart. The more threads
// run, the longer a look takes; without the share for more cores, 32 busy threads got 45 looks a second, too few to tell
// what they do in a short recording. The values are CPU time: they stay right.
#define MACHINE_SHARE 120
#define LEAST_SHARE 30
#define MOST_SHARE 10
#define WAKE_MICROSECONDS 30 // from the interrupt to the first look
#define SHORTEST_WAIT 6000   // 0.6 ms in 100 ns: a timer of Windows cannot wait for less than 0.5 ms

// A timer of Windows ends at an interrupt of the clock, and at such an interrupt Windows also wakes the threads of the app
// whose waits are over. A look right after the timer therefore sees what such a thread does in its first half millisecond
// far too seldom or too often (measured: 0.1 to 2 times as often as the rest), and no rule for the threads that it finds
// just woken puts that right. A look at a moment of its own does: the timer ends one interval of the clock earlier, and
// the loop spins up to the moment, a quarter of a millisecond on average. That is CPU time, and at this priority it would
// be taken from the app where every core is busy. So the loop does it while a core is idle, and may then use a quarter
// of a core: the more looks, the less it matters that its own interrupts wake waiting threads as well.
#define EXACT_SHARE 4
#define IDLE_CHECK 1000000 // 100 ms in 100 ns
#define LONGEST_CLOCK 20000 // 2 ms: with a coarser clock the spin would cost too much
#define QUIET_LOOKS 64      // after so many looks in which no thread of the app had run, the loop does not spin: an app that waits costs nothing

static u64 next_random(u64 *random)
{
    *random ^= *random << 13; *random ^= *random >> 7; *random ^= *random << 17;
    return *random;
}

// The time to the next look, exponentially distributed: then at every moment the next look is as near as at any other,
// whatever the app does in step with a clock or with this loop.
static i64 random_time(u64 *random, i64 mean)
{
    u64 value = next_random(random);
    u32 zeros = (u32)__builtin_clzll(value | 1);
    i64 fraction = (i64)((value << zeros << 1) >> 54); // of 1024
    return mean * ((i64)(zeros + 1) * 1024 - fraction) / 1024 * 693 / 1000; // -ln of a number from 0 to 1
}

// How long the shortest timer takes, in ticks of the performance counter: the time from one interrupt of the clock to the
// next. The median of some: one that ended late is followed by a short one. 0 where the clock is too coarse.
static i64 clock_interval(HANDLE timer, i64 frequency)
{
    i64 last = 0, at, one = -1, gaps[9];
    int n, m;
    for (n = 0; n < 10; n++)
    {
        if (!SetWaitableTimer(timer, &one, 0, 0, 0, 0) || WaitForSingleObject(timer, 100) != 0) return 0;
        QueryPerformanceCounter(&at);
        if (n > 0)
        {
            if ((at - last) * 10000000 / frequency > 5 * LONGEST_CLOCK) return 0;
            for (m = n - 1; m > 0 && gaps[m - 1] > at - last; m--) gaps[m] = gaps[m - 1];
            gaps[m] = at - last;
        }
        last = at;
    }
    return gaps[4] * 10000000 / frequency > LONGEST_CLOCK ? 0 : gaps[4];
}

// Runs until the stop event is set. 0, or the error of the call that failed.
EXPORT u32 dpp_sampler_run(Sampler *s)
{
    // GetThreadContext wants 16-byte alignment.
    u8 context[CONTEXT_SIZE] __attribute__((aligned(16)));
    HANDLE handles[2];
    u64 random = 0x9E3779B97F4A7C15ull;
    u32 result = 0;
    i64 frequency, busy = 0; // CPU cycles per look, on average
    i64 share = MACHINE_SHARE / s->processors;
    i64 interval, guard, target, checked;
    u64 used, idle = 0, idle_before = 0, kernel, user;
    int exact = 0, spun = 0, quiet = 0;
    if (share > LEAST_SHARE) share = LEAST_SHARE;
    if (share < MOST_SHARE) share = MOST_SHARE;
    QueryPerformanceFrequency(&frequency);
    QueryThreadCycleTime(CURRENT_THREAD, &used);
    HANDLE timer = CreateWaitableTimerExW(0, 0, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (!timer) return GetLastError();
    // The suspended thread must not wait for this one to get a core back.
    SetThreadPriority(CURRENT_THREAD, THREAD_PRIORITY_TIME_CRITICAL);
    handles[0] = s->stop;
    handles[1] = timer;
    interval = clock_interval(timer, frequency);
    guard = interval + interval / 8;
    s->clock = (u64)(interval * 10000000 / frequency);
    GetSystemTimes(&idle_before, &kernel, &user);
    QueryPerformanceCounter(&checked);
    target = checked;
    for (;;)
    {
        i64 due, asked, before, now, period = s->period;
        int waited = 0, spin = exact && quiet < QUIET_LOOKS;
        i64 least = busy * 10000 / s->cycles_per_ms * (spin ? EXACT_SHARE : share);
        u32 i, count, woke;
        u64 own;
        if (period < least) period = least;
        due = random_time(&random, period);
        // Every time on another core: where all are busy, the thread that has to make room is not always the same one.
        SetThreadIdealProcessor(CURRENT_THREAD, (u32)(s->ticks % s->processors));
        if (spin)
        {
            QueryPerformanceCounter(&now);
            if (!spun) target = now;
            spun = 1;
            target += due * frequency / 10000000;
            if (target < now) target = now;
            if (target - now > guard)
            {
                due = -((target - now - guard) * 10000000 / frequency);
                if (due > -1) due = -1;
                if (!SetWaitableTimer(timer, &due, 0, 0, 0, 0)) { result = GetLastError(); break; }
                woke = WaitForMultipleObjects(2, handles, 0, 0xFFFFFFFFu);
                if (woke != 1) { if (woke != 0) result = GetLastError(); break; }
                QueryPerformanceCounter(&now);
                // Too late for that moment: then at another one, and not at this interrupt.
                if (now > target) target = now + (i64)(next_random(&random) % (u64)guard);
            }
            else if (WaitForSingleObject(s->stop, 0) == 0) break;
            do { __builtin_ia32_pause(); QueryPerformanceCounter(&before); } while (before < target);
            s->exact++;
        }
        else if (due >= SHORTEST_WAIT)
        {
            waited = 1;
            spun = 0;
            due = -due;
            if (!SetWaitableTimer(timer, &due, 0, 0, 0, 0)) { result = GetLastError(); break; }
            woke = WaitForMultipleObjects(2, handles, 0, 0xFFFFFFFFu);
            if (woke != 1) { if (woke != 0) result = GetLastError(); break; }
            QueryPerformanceCounter(&before);
        }
        else
        {
            if (WaitForSingleObject(s->stop, 0) == 0) break;
            spun = 0;
            QueryPerformanceCounter(&asked);
            do QueryPerformanceCounter(&before); while ((before - asked) * 10000000 / frequency < due);
        }
        s->ticks++;
        quiet++;
        count = __atomic_load_n(&s->slot_count, __ATOMIC_ACQUIRE);
        for (i = 0; i < count; i++)
        {
            Slot *slot = &s->slots[i];
            u64 first, second, seen;
            u32 state = __atomic_load_n(&slot->state, __ATOMIC_ACQUIRE);
            if (state == SLOT_RETIRE) { __atomic_store_n(&slot->state, SLOT_FREE, __ATOMIC_RELEASE); continue; }
            if (state != SLOT_LIVE || !QueryThreadCycleTime(slot->thread, &first)) continue;
            if (first == slot->seen_cycles) continue; // it has not run since the last tick
            quiet = 0;
            seen = slot->seen_cycles;
            slot->seen_cycles = first;
            // On a CPU at this moment? Then its cycles go on. A thread that ran and waits now would show its wait.
            if (!QueryThreadCycleTime(slot->thread, &second)) continue;
            if (second == first) { s->off_cpu++; continue; }
            // Right after a timer: the interrupt that ended it woke threads of the app as well. One that has run no longer
            // than since then was not running at the moment of the look; without this, whatever a thread does first after
            // a wait had up to three times its CPU time (and with it, it has too little: see above).
            QueryPerformanceCounter(&now);
            if (waited && (i64)(second - seen) < ((now - before) * 1000000 / frequency + WAKE_MICROSECONDS) * s->cycles_per_ms / 1000) { s->woken++; continue; }
            sample(s, slot, second, period, context);
        }
        if (s->written - s->read > s->ring_size / 2) SetEvent(s->data);
        QueryPerformanceCounter(&now);
        s->busy += (u64)(now - before);
        QueryThreadCycleTime(CURRENT_THREAD, &own);
        busy += ((i64)(own - used) - busy) / 16;
        used = own;
        // Is a core idle? Of the whole machine: the spin must not take time from another program either. Once it spins,
        // it stays with it down to half a core, as a part of what is missing then is its own.
        if (guard && (now - checked) * 10000000 / frequency >= IDLE_CHECK && GetSystemTimes(&idle, &kernel, &user))
        {
            i64 tenths = (i64)(idle - idle_before) * 10 / ((now - checked) * 10000000 / frequency);
            int free = tenths >= (exact ? 5 : 10);
            if (s->options & 1) free = 0;
            if (s->options & 2) free = 1;
            exact = free;
            idle_before = idle;
            checked = now;
        }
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
