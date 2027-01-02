// The sampling loop of the macOS CPU sampler (MacCpuSource.cs). It is native, on a thread that the .NET runtime does not
// know, because it must run on while the runtime stops every managed thread for a GC: a managed loop that a GC stops
// while it holds a suspended thread would deadlock with it (the GC waits for that thread, the loop for the GC).
//
// For each thread that is on a CPU at this moment: suspend it, read its registers, follow its frame pointers, resume it.
// The one rule: between thread_suspend and thread_resume there is nothing that can take a lock in user space (no malloc,
// no pthread, no Objective-C, no logging, no loader: the library is linked so that every symbol is bound at load). The
// suspended thread may hold any of these locks. What runs there: Mach calls on the thread, on its CPU time and its
// stack, and the walk through the copy of the stack.
//
// The loop itself can be stopped while it holds a thread: the .NET runtime asks the kernel for the registers of every
// thread of the process at each GC (FlushProcessWriteBuffers), which stops each one until the asking thread has had a
// core again, and on a crowded machine that took up to 0.7 s. So a second thread watches: a thread that has been held
// for longer than HOLD_NANOS is resumed by it, and the loop drops that sample. The runtime stops one thread at a time,
// so the two are not stopped together.
//
// No Apple SDK: the few declarations are in macos_abi.h, and scripts/build-native-macos.sh compiles it on any OS.
#include <stdatomic.h>
#include "macos_abi.h"

#define EXPORT __attribute__((visibility("default")))
#define MAX_FRAMES 1000
#define STACK_BYTES 16384 // of a stack, copied at once
#define TOP_WORDS 512 // of a stack, in an x64 sample
#define RING_BYTES (16u << 20)
#define LIST_NANOS 10000000 // between two lists of the threads, up to 5 times this when a list takes long
#define MAX_PERIOD_NANOS 30000000 // between two ticks on average, whatever they cost: with fewer, long functions get lost
#define HOLD_NANOS 1000000 // a thread held for longer is resumed by the watching thread
#define WATCH_NANOS 1000000 // between two looks of the watching thread
#define WATCH_SLEEP_NANOS 10000000 // its longest sleep while the loop sleeps: so long the stop of a recording may wait for it
#define QUIET_NANOS 200000000 // a thread that waits for longer is looked at seldom
#define AWAKE_NANOS 20000000 // a thread that is looked at seldom and has worked for so long is looked at in every tick again

enum {
    // A sample. Without it (and FLAG_NAME and FLAG_ENDED): the thread waits, and used this CPU time before. Such a record has
    // one word of data: a time before the loop looked at the thread. At that time or later it was there.
    FLAG_RUNNING = 1,
    FLAG_TRUNCATED = 2, // the callers are missing from the last frame on
    FLAG_LINK = 4,      // the last address is the link register (arm64)
    FLAG_NAME = 8,      // not a stack: the name of the thread, 64 bytes
    FLAG_ENDED = 16,    // the thread is gone
    // x64: after the frames come the innermost words of the stack, as they were with the sample, the address of the first of
    // them, the frame pointer, and how many they are. .NET's OSR code needs them (OsrCallers.cs).
    FLAG_STACK = 32,
};

typedef struct { uint32_t bytes, flags; uint64_t tid, time, cpu; uint64_t frames[]; } record_t; // 32 bytes, then the frames, leaf first

// Read by the managed side after the stop (MacInterop.SamplerStatistics).
typedef struct {
    uint64_t ticks, samples, lost, failed, skipped;
    uint64_t held_total_ns, held_max_ns; // how long a thread was suspended
    uint64_t wait_max_ns; // how long it took a thread to stop: one that is ready to run needs a core for it first
    uint64_t cpu_ns, elapsed_ns, most_threads, unlisted;
    uint64_t watcher_cpu_ns; // of cpu_ns, what the watching thread used
    uint64_t rescued; // threads that the watching thread resumed, because the loop was stopped while it held them
} stats_t;

typedef struct { dpp_port port; int seen, seldom; uint64_t worked, awake, tid, cpu, name[8]; } known_t;

typedef struct {
    dpp_pthread thread, watcher;
    _Atomic int stop, watcher_stop; // the watching thread leaves after the loop: the loop may hold a thread to its end
    _Atomic dpp_port port, watcher_port;
    // The thread that the loop is about to suspend or holds: a number for this very time (30 bits), its port (32 bits)
    // and PENDING or HELD. 0: none. Whoever takes it out resumes the thread.
    _Atomic uint64_t hold;
    _Atomic uint64_t hold_since;  // mach time
    _Atomic int32_t hold_count;   // how often the thread was suspended before the loop's own time
    _Atomic uint64_t verdict;     // the hold that the watching thread took last and resumed
    _Atomic uint64_t verdict_time;
    _Atomic uint64_t verdict_from; // the thread may have been suspended since: it was resumed while the loop was still in its call
    _Atomic uint64_t idle_until;  // mach time: the loop holds no thread before, so the watching thread may sleep as long
    uint64_t hold_number;
    uint32_t period_ns, delay_ns;
    uint64_t *ring;
    _Atomic uint64_t head, tail; // bytes written and read, ever
    known_t *known; uint32_t count, capacity;
    stats_t stats;
#if defined(__aarch64__)
    uint64_t scratch[MAX_FRAMES + 2];
#else
    uint64_t scratch[MAX_FRAMES + 2 + TOP_WORDS + 3];
    uint64_t top[TOP_WORDS], top_from; uint32_t top_words;
#endif
    uint64_t stack[STACK_BYTES / 8];
} sampler_t;

static dpp_timebase s_timebase;
static inline uint64_t to_ns(uint64_t t) { return t * s_timebase.numer / s_timebase.denom; }
static inline uint64_t from_ns(uint64_t t) { return t * s_timebase.denom / s_timebase.numer; }
static inline uint64_t now_ns(void) { return to_ns(mach_absolute_time()); }

// Without the signature that arm64e system code puts into the high bits of a return address.
static inline uint64_t strip(uint64_t address) { return address & 0x00007FFFFFFFFFFFull; }

enum { PENDING = 1, HELD = 2, RESUMING = 3 };

static int suspended_times(dpp_port port, int32_t *count) {
    dpp_thread_basic_info info; uint32_t n = DPP_COUNT(info, int32_t);
    if (thread_info(port, DPP_THREAD_BASIC_INFO, (int32_t *)&info, &n) != 0) return 0;
    *count = info.suspend_count;
    return 1;
}

static int look(dpp_port port, dpp_thread_extended_info *info, uint64_t *cpu) {
    uint32_t n = DPP_COUNT(*info, int32_t);
    if (thread_info(port, DPP_THREAD_EXTENDED_INFO, (int32_t *)info, &n) != 0) return 0;
    *cpu = info->user_time + info->system_time;
    return 1;
}

// Runs while the thread is suspended: see the rule above. The frames go to s->scratch; returns how many, 0 for none.
__attribute__((noinline)) static uint32_t read_thread(sampler_t *s, dpp_port port, uint32_t *flags, uint64_t *cpu) {
#if defined(__aarch64__)
    dpp_arm_thread_state64 state;
    uint32_t n = DPP_COUNT(state, uint32_t);
    if (thread_get_state(port, DPP_ARM_THREAD_STATE64, (uint32_t *)&state, &n) != 0) return 0;
    uint64_t pc = state.pc, fp = state.fp, sp = state.sp;
#else
    dpp_x86_thread_state64 state;
    uint32_t n = DPP_COUNT(state, uint32_t);
    if (thread_get_state(port, DPP_X86_THREAD_STATE64, (uint32_t *)&state, &n) != 0) return 0;
    uint64_t pc = state.rip, fp = state.rbp, sp = state.rsp;
#endif
    dpp_thread_extended_info info;
    if (!look(port, &info, cpu)) return 0; // exact now: the thread is off the core

    uint32_t count = 0;
    s->scratch[count++] = strip(pc);
#if !defined(__aarch64__)
    s->top_words = 0, s->top_from = 0;
    const uint64_t bp = fp;
#endif
    uint64_t start = sp, size = 0;
    dpp_vm_region_basic_info_64 region; uint32_t rn = DPP_COUNT(region, int32_t); dpp_port object = 0;
    if (mach_vm_region(mach_task_self_, &start, &size, DPP_VM_REGION_BASIC_INFO_64, (int32_t *)&region, &rn, &object) == 0 &&
        start <= sp && (region.protection & DPP_VM_PROT_READ)) {
        uint64_t end = start + size, low = sp, from = 0, to = 0; // s->stack has what is at [from, to)
        while (count < MAX_FRAMES) {
            if (fp == 0) break;
            if (fp < low || (fp & 7) || end - fp < 16 || fp >= end) { *flags |= FLAG_TRUNCATED; break; }
            if (fp < from || fp + 16 > to) {
                // The kernel copies it, although the thread is stopped: one that is just ending can still give its stack
                // back, inside the kernel, and a plain read would then end the app.
                from = fp - (sp & ~7ull) < STACK_BYTES - 16 ? sp & ~7ull : fp;
                uint64_t want = end - from < STACK_BYTES ? end - from : STACK_BYTES, got = 0;
                to = from + want;
                if (mach_vm_read_overwrite(mach_task_self_, from, want, (uint64_t)(uintptr_t)s->stack, &got) != 0 || got != want) { *flags |= FLAG_TRUNCATED; break; }
#if !defined(__aarch64__)
                if (count == 1 && from == (sp & ~7ull)) {
                    s->top_from = from;
                    s->top_words = want / 8 < TOP_WORDS ? (uint32_t)(want / 8) : TOP_WORDS;
                    for (uint32_t i = 0; i < s->top_words; i++) s->top[i] = s->stack[i];
                }
#endif
            }
            const uint64_t *at = s->stack + (fp - from) / 8;
            uint64_t next = at[0], ret = strip(at[1]);
            if (ret == 0) break; // the first frame of the thread
            s->scratch[count++] = ret;
            low = fp + 16;
            fp = next;
        }
        if (count == MAX_FRAMES) *flags |= FLAG_TRUNCATED;
    } else *flags |= FLAG_TRUNCATED;
#if defined(__aarch64__)
    s->scratch[count++] = strip(state.lr);
    *flags |= FLAG_LINK;
#else
    for (uint32_t i = 0; i < s->top_words; i++) s->scratch[count++] = s->top[i];
    s->scratch[count++] = s->top_from;
    s->scratch[count++] = bp;
    s->scratch[count++] = s->top_words;
    *flags |= FLAG_STACK;
#endif
    return count;
}

// Nothing is suspended here. The kernel reads the code, so that it may be gone.
static int behind_system_call(uint64_t pc) {
#if defined(__aarch64__)
    uint32_t code = 0; const uint32_t call = 0xD4001001u; // svc #0x80
#else
    uint16_t code = 0; const uint16_t call = 0x050Fu; // syscall
#endif
    uint64_t got = 0;
    return mach_vm_read_overwrite(mach_task_self_, pc - sizeof code, sizeof code, (uint64_t)(uintptr_t)&code, &got) == 0 && code == call;
}

static int emit(sampler_t *s, uint32_t flags, uint64_t tid, uint64_t time, uint64_t cpu, const uint64_t *data, uint32_t words) {
    uint32_t bytes = (uint32_t)sizeof(record_t) + words * 8;
    uint64_t head = atomic_load_explicit(&s->head, memory_order_relaxed), tail = atomic_load_explicit(&s->tail, memory_order_acquire);
    if (RING_BYTES - (head - tail) < bytes) { s->stats.lost++; return 0; }
    const uint64_t first[4] = { bytes | (uint64_t)flags << 32, tid, time, cpu };
    uint64_t mask = RING_BYTES / 8 - 1, at = head / 8;
    for (uint32_t i = 0; i < 4; i++) s->ring[at++ & mask] = first[i];
    for (uint32_t i = 0; i < words; i++) s->ring[at++ & mask] = data[i];
    atomic_store_explicit(&s->head, head + bytes, memory_order_release);
    return 1;
}

static void name_thread(sampler_t *s, known_t *k, const dpp_thread_extended_info *info) {
    union { char text[64]; uint64_t words[8]; } name;
    uint64_t changed = 0;
    for (int i = 0; i < 64; i++) name.text[i] = info->name[i];
    for (int i = 0; i < 8; i++) changed |= name.words[i] ^ k->name[i];
    if (changed == 0 || !emit(s, FLAG_NAME, k->tid, now_ns(), 0, name.words, 8)) return;
    for (int i = 0; i < 8; i++) k->name[i] = name.words[i];
}

static void list_threads(sampler_t *s, dpp_port self, int first) {
    dpp_port *ports; uint32_t count;
    uint64_t began = now_ns();
    if (task_threads(mach_task_self_, &ports, &count) != 0) return;
    if (count > s->stats.most_threads) s->stats.most_threads = count;
    uint32_t was = s->count, hint = 0;
    for (uint32_t i = 0; i < was; i++) s->known[i].seen = 0;
    for (uint32_t i = 0; i < count; i++) {
        // The kernel lists them in the same order each time, so the next one is nearly always where the last one was found.
        uint32_t k = 0;
        for (; k < was; k++) if (s->known[(hint + k) % was].port == ports[i]) break;
        if (k < was) { hint = (hint + k) % was; s->known[hint].seen = 1; hint++; }
        dpp_thread_identifier_info id; uint32_t n = DPP_COUNT(id, int32_t);
        if (k < was || ports[i] == self || ports[i] == atomic_load(&s->watcher_port) || thread_info(ports[i], DPP_THREAD_IDENTIFIER_INFO, (int32_t *)&id, &n) != 0) {
            mach_port_deallocate(mach_task_self_, ports[i]);
            continue;
        }
        if (s->count == s->capacity) { // nothing is suspended here
            known_t *more = realloc(s->known, 2ull * s->capacity * sizeof(known_t));
            if (more == 0) { s->stats.unlisted++; mach_port_deallocate(mach_task_self_, ports[i]); continue; }
            s->known = more; s->capacity *= 2;
        }
        known_t *fresh = &s->known[s->count++]; // it keeps the right to the port, so that the name is not used again
        *fresh = (known_t){ .port = ports[i], .seen = 1, .tid = id.thread_id, .worked = mach_absolute_time() };
        dpp_thread_extended_info info; uint64_t cpu;
        if (first && look(ports[i], &info, &cpu)) { // one that begins later counts from 0
            fresh->cpu = cpu;
            emit(s, 0, id.thread_id, now_ns(), cpu, &began, 1);
        }
    }
    vm_deallocate(mach_task_self_, (uintptr_t)ports, count * sizeof(dpp_port));
    for (uint32_t i = 0, kept = 0, all = s->count; i < all; i++) {
        if (s->known[i].seen) { if (kept != i) s->known[kept] = s->known[i]; kept++; }
        else {
            emit(s, FLAG_ENDED, s->known[i].tid, now_ns(), s->known[i].cpu, 0, 0);
            mach_port_deallocate(mach_task_self_, s->known[i].port);
        }
        s->count = kept;
    }
}

// ln(u) for u = (random + 1) / 2^32: ln(2^-n * m) with m in [1, 2).
static double log_uniform(uint32_t random) {
    uint64_t v = (uint64_t)random + 1; int bit = 63 - __builtin_clzll(v);
    double m = (double)v / (double)(1ull << bit), t = (m - 1) / (m + 1), t2 = t * t;
    return 2 * t * (1 + t2 * (1.0 / 3 + t2 * (1.0 / 5 + t2 * (1.0 / 7 + t2 / 9)))) + (bit - 32) * 0.693147180559945;
}

static uint32_t next_random(uint32_t r) { r ^= r << 13; r ^= r >> 17; r ^= r << 5; return r; }

// tick: when the timer of this tick fired, or when it began if it had none.
static void sample(sampler_t *s, known_t *k, uint64_t tick) {
    dpp_thread_extended_info info; uint64_t before;
    if (!look(k->port, &info, &before)) return;
    int running = info.run_state == DPP_TH_STATE_RUNNING;
    if (!running && before == k->cpu) {
        k->awake = 0;
        if (tick > k->worked && to_ns(tick - k->worked) > QUIET_NANOS) k->seldom = 1;
        return;
    }
    k->worked = tick;
    if (k->awake == 0) k->awake = tick;
    else if (k->seldom && to_ns(tick - k->awake) > AWAKE_NANOS) k->seldom = 0;
    name_thread(s, k, &info);
    if (!running) {
        uint64_t looked = to_ns(tick);
        if (emit(s, 0, k->tid, now_ns(), before, &looked, 1)) k->cpu = before;
        return;
    }
    uint32_t flags = FLAG_RUNNING; uint64_t cpu = before;
    int32_t count;
    if (!suspended_times(k->port, &count)) return;
    uint64_t start = mach_absolute_time();
    uint64_t word = (++s->hold_number & 0x3FFFFFFF) << 34 | (uint64_t)k->port << 2, expected = word | PENDING;
    atomic_store(&s->hold_count, count);
    atomic_store(&s->hold_since, start);
    atomic_store(&s->hold, word | PENDING);
    int suspended = thread_suspend(k->port) == 0, mine = 0;
    uint64_t resumed_at = 0, rescued_ns = 0;
    uint64_t stopped = mach_absolute_time();
    uint32_t frames = 0;
    if (!suspended) mine = atomic_compare_exchange_strong(&s->hold, &expected, 0);
    else if (atomic_compare_exchange_strong(&s->hold, &expected, word | HELD)) {
        atomic_store(&s->hold_since, stopped); // the watching thread may have read the older time: then it comes a little early
        frames = read_thread(s, k->port, &flags, &cpu);
        expected = word | HELD;
        mine = atomic_compare_exchange_strong(&s->hold, &expected, word | RESUMING);
        if (mine) {
            // The time before the call counts: where the loop itself is stopped at the end of the call (seen for up to
            // 40 ms), the thread runs already (the watching thread found it so every time). Where the loop is stopped
            // before the call has resumed the thread, the watching thread does it; the loop's own call then fails.
            resumed_at = mach_absolute_time();
            thread_resume(k->port);
            if (atomic_exchange(&s->hold, 0) != (word | RESUMING)) {
                while ((atomic_load(&s->verdict) & ~3ull) != word) mach_wait_until(mach_absolute_time() + from_ns(20000));
                resumed_at = atomic_load(&s->verdict_time);
                s->stats.rescued++;
            }
        }
    }
    uint64_t end = mine && resumed_at != 0 ? resumed_at : mach_absolute_time();
    if (!mine) {
        // The watching thread took it and resumed the thread, because this one stood still.
        while ((atomic_load(&s->verdict) & ~3ull) != word) mach_wait_until(mach_absolute_time() + from_ns(20000));
        end = atomic_load(&s->verdict_time);
        // Resumed while this thread was still in its call: the hold counts from the last moment at which the thread
        // was seen to run, which is too long rather than too short.
        uint64_t from = atomic_load(&s->verdict_from);
        if (from < stopped) { rescued_ns = to_ns(end - from); stopped = end; }
        s->stats.rescued++;
        frames = 0;
    }
    if (!suspended) { s->stats.failed++; return; }
    uint64_t held = rescued_ns != 0 ? rescued_ns : end > stopped ? to_ns(end - stopped) : 0, wait = stopped > start ? to_ns(stopped - start) : 0;
    s->stats.held_total_ns += held;
    if (held > s->stats.held_max_ns) s->stats.held_max_ns = held;
    if (wait > s->stats.wait_max_ns) s->stats.wait_max_ns = wait;
    if (!mine) return; // the stack may be of a thread that ran: no sample, its CPU time is in the next one
    if (frames == 0) { s->stats.failed++; return; }
    // This very tick woke it: not a sample. The kernel lets timers of the app fire together with ours, so these are many,
    // always at the start of their work. Nor one that was woken and has not run yet: its stack is that of the wait. (Its
    // CPU time stands still and it is just behind a system call. One that stands still elsewhere lost its core, maybe to
    // this thread, and its stack is where it used its time.) The CPU time stays for the thread's next sample.
    if (cpu - k->cpu <= to_ns(end - tick) || (cpu == before && behind_system_call(s->scratch[0]))) { s->stats.skipped++; return; }
    // The time at which it stood still, not the one of the call, which can wait for long: the CPU time is that of then.
    if (!emit(s, flags, k->tid, to_ns(stopped), cpu, s->scratch, frames)) return; // the time goes to the next sample
    s->stats.samples++;
    k->cpu = cpu;
}

EXPORT uint64_t dpp_sampler_cpu(sampler_t *s);
EXPORT sampler_t *dpp_sampler_start_delayed(uint32_t period_ns, uint32_t delay_ns);

static void real_time(dpp_port self, uint64_t period_ns) {
    // Real time, as audio threads have it: the thread runs when its time comes, also when every core is busy.
    dpp_time_constraint_policy policy = { (uint32_t)from_ns(period_ns), (uint32_t)from_ns(200000), (uint32_t)from_ns(500000), 1 };
    thread_policy_set(self, DPP_THREAD_TIME_CONSTRAINT_POLICY, (int32_t *)&policy, DPP_COUNT(policy, int32_t));
}

// Resumes a thread that the loop has held for too long. It makes Mach calls and nothing else, as the loop does.
static void *watch(void *argument) {
    sampler_t *s = argument;
    pthread_setname_np("dotnet-pprof watcher");
    const uint32_t all = ~0u;
    pthread_sigmask(DPP_SIG_BLOCK, &all, 0);
    dpp_port self = pthread_mach_thread_np(pthread_self());
    real_time(self, WATCH_NANOS);
    atomic_store(&s->watcher_port, self);
    uint64_t asked = 0, asked_at = 0; // the hold whose thread was not suspended at the last look
    while (!atomic_load_explicit(&s->watcher_stop, memory_order_relaxed)) {
        // Not while the loop sleeps: waking 1000 times a second cost 3.5 % of a core on an Intel Mac.
        uint64_t next = mach_absolute_time() + from_ns(WATCH_NANOS), idle = atomic_load(&s->idle_until);
        if (idle > next) next = idle < next + from_ns(WATCH_SLEEP_NANOS) ? idle : next + from_ns(WATCH_SLEEP_NANOS);
        mach_wait_until(next);
        uint64_t hold = atomic_load(&s->hold);
        if (hold == 0) continue;
        uint64_t since = atomic_load(&s->hold_since), now = mach_absolute_time();
        int32_t before = atomic_load(&s->hold_count), count;
        if (now < since || to_ns(now - since) < HOLD_NANOS) continue;
        dpp_port port = (dpp_port)(hold >> 2);
        // The loop is in its call that suspends the thread, or in the one that resumes it: only a thread that is
        // suspended now is resumed here (a resume would else do nothing, or end a suspension that is somebody else's).
        // The hold stays, and the next look asks again: the loop can wait in its call for long before the thread is
        // suspended (a 0.9 s hold was seen when the hold was given up at this point).
        if ((hold & 3) != HELD && (!suspended_times(port, &count) || count <= before)) { asked = hold; asked_at = now; continue; }
        if (!atomic_compare_exchange_strong(&s->hold, &hold, 0)) continue; // the loop went on
        thread_resume(port);
        atomic_store(&s->verdict_from, (hold & 3) != PENDING ? ~0ull : asked == hold ? asked_at : since);
        atomic_store(&s->verdict_time, mach_absolute_time());
        atomic_store(&s->verdict, hold & ~3ull);
    }
    return 0;
}

static void *run(void *argument) {
    sampler_t *s = argument;
    pthread_setname_np("dotnet-pprof sampler");
    const uint32_t all = ~0u;
    pthread_sigmask(DPP_SIG_BLOCK, &all, 0); // no handler of the app runs on this thread, least of all in the window
    dpp_port self = pthread_mach_thread_np(pthread_self()); // the pthread's own right, not one to give back
    atomic_store(&s->port, self);
    real_time(self, s->period_ns);

    uint64_t began = mach_absolute_time(), listed = 0, list_every = LIST_NANOS;
    uint32_t random = (uint32_t)began | 1;
    uint64_t due = 0; // when the timer was to fire; this thread may run only some time after it did
    double average = 0; // the CPU time of a tick
    dpp_thread_extended_info info; uint64_t cpu, own = 0;
    if (s->delay_ns != 0) mach_wait_until(began + from_ns(s->delay_ns));
    if (look(self, &info, &cpu)) own = cpu;
    while (!atomic_load_explicit(&s->stop, memory_order_relaxed)) {
        uint64_t tick = mach_absolute_time(), fired = due ? due : tick;
        if (listed == 0 || to_ns(tick - listed) >= list_every) {
            list_threads(s, self, listed == 0);
            listed = tick;
            uint64_t took = to_ns(mach_absolute_time() - tick); // at most about 1/100 of a core, but often enough to see new threads
            list_every = took * 100 < LIST_NANOS ? LIST_NANOS : took * 100 > 5 * LIST_NANOS ? 5 * LIST_NANOS : took * 100;
        }
        for (uint32_t i = 0; i < s->count; i++) {
            // A thread that did nothing for a while is looked at in one of 8 ticks, chosen at random: that a program has
            // hundreds of waiting threads must not cost much. This stays so while it works for a short time between waits:
            // looking closely from the first sample on would give more to what comes late in that work.
            if (s->known[i].seldom && ((random = next_random(random)) & 0x700)) continue;
            sample(s, &s->known[i], fired);
        }
        s->stats.ticks++;
        // The time to the next tick is random (exponential, at most 4 periods): so it says nothing about where in its work
        // a thread is, whatever rhythm the work has. The period grows so that the ticks take about 1/20 of a core: this
        // thread's own CPU time counts, not how long the tick took, because it can be interrupted.
        if (look(self, &info, &cpu)) {
            // Not the first one: it lists every thread, and all code and memory is new to it. On a slow machine it alone
            // would put the next ticks some hundred milliseconds apart.
            uint64_t ticks = s->stats.ticks - 1;
            if (ticks > 0) average += ((double)(cpu - own) - average) / (ticks < 64 ? (double)ticks : 64);
            own = cpu;
        }
        double period = s->period_ns; if (average * 20 > period) period = average * 20;
        if (period > MAX_PERIOD_NANOS) period = MAX_PERIOD_NANOS;
        random = next_random(random);
        double wait = period * -log_uniform(random); if (wait > 4 * period) wait = 4 * period;
        uint64_t next = tick + from_ns((uint64_t)wait);
        due = 0;
        if (next > mach_absolute_time()) { due = next; atomic_store(&s->idle_until, next); mach_wait_until(next); }
    }
    uint64_t ending = now_ns();
    for (uint32_t i = 0; i < s->count; i++) { // the last CPU times
        known_t *k = &s->known[i];
        if (look(k->port, &info, &cpu)) {
            name_thread(s, k, &info);
            if (cpu != k->cpu) emit(s, 0, k->tid, now_ns(), cpu, &ending, 1);
        }
        mach_port_deallocate(mach_task_self_, k->port);
    }
    s->stats.cpu_ns = dpp_sampler_cpu(s);
    if (look(atomic_load(&s->watcher_port), &info, &cpu)) s->stats.watcher_cpu_ns = cpu;
    s->stats.elapsed_ns = to_ns(mach_absolute_time() - began);
    return 0;
}

// What the managed side has to agree on: the size of the statistics.
EXPORT uint32_t dpp_sampler_size(void) { return sizeof(stats_t); }

EXPORT sampler_t *dpp_sampler_start(uint32_t period_ns) { return dpp_sampler_start_delayed(period_ns, 0); }

// For tests: the loop looks at the threads for the first time only after the delay, as on a machine that lets it wait for a core.
EXPORT sampler_t *dpp_sampler_start_delayed(uint32_t period_ns, uint32_t delay_ns) {
    mach_timebase_info(&s_timebase);
    sampler_t *s = calloc(1, sizeof *s);
    if (s == 0) return 0;
    s->period_ns = period_ns;
    s->delay_ns = delay_ns;
    s->capacity = 256;
    s->ring = malloc(RING_BYTES);
    s->known = malloc(s->capacity * sizeof(known_t));
    // The watching thread first: the loop must know it, so as not to take it for a thread of the app.
    if (s->ring != 0 && s->known != 0 && pthread_create(&s->watcher, 0, watch, s) == 0) {
        while (atomic_load(&s->watcher_port) == 0) mach_wait_until(mach_absolute_time() + from_ns(50000));
        if (pthread_create(&s->thread, 0, run, s) == 0) return s;
        atomic_store(&s->watcher_stop, 1);
        pthread_join(s->watcher, 0);
    }
    free(s->ring); free(s->known); free(s);
    return 0;
}

// The CPU time that the sampler's two threads have used so far.
EXPORT uint64_t dpp_sampler_cpu(sampler_t *s) {
    dpp_thread_extended_info info; uint64_t cpu, sum = 0;
    dpp_port port = atomic_load(&s->port), watcher = atomic_load(&s->watcher_port);
    if (port != 0 && look(port, &info, &cpu)) sum += cpu;
    if (watcher != 0 && look(watcher, &info, &cpu)) sum += cpu;
    return sum;
}

// The samples that found no room so far. It is asked while the loop goes on: only those in the recording's window count.
EXPORT uint64_t dpp_sampler_lost(sampler_t *s) { return __atomic_load_n(&s->stats.lost, __ATOMIC_RELAXED); }

// Writes the id and the CPU time of every thread of the process. The time is ~0 where it cannot be read.
// Returns the number of threads, or 0 where the kernel gives no list.
// Writes nothing where that number is above the capacity (in threads). The caller then tries again with more room.
// Any thread may call it.
EXPORT uint32_t dpp_sampler_threads(uint64_t *pairs, uint32_t capacity) {
    dpp_port *ports; uint32_t count, written = 0;
    if (task_threads(mach_task_self_, &ports, &count) != 0) return 0;
    for (uint32_t i = 0; i < count; i++) {
        dpp_thread_identifier_info id; uint32_t n = DPP_COUNT(id, int32_t);
        dpp_thread_extended_info info; uint64_t cpu;
        if (count <= capacity && thread_info(ports[i], DPP_THREAD_IDENTIFIER_INFO, (int32_t *)&id, &n) == 0) {
            pairs[2 * written] = id.thread_id;
            pairs[2 * written++ + 1] = look(ports[i], &info, &cpu) ? cpu : ~0ull;
        }
        mach_port_deallocate(mach_task_self_, ports[i]);
    }
    vm_deallocate(mach_task_self_, (uintptr_t)ports, count * sizeof(dpp_port));
    return count <= capacity ? written : count;
}

// Copies whole records. One reader at a time.
EXPORT uint32_t dpp_sampler_read(sampler_t *s, uint64_t *buffer, uint32_t bytes) {
    uint64_t tail = atomic_load_explicit(&s->tail, memory_order_relaxed), head = atomic_load_explicit(&s->head, memory_order_acquire);
    uint64_t mask = RING_BYTES / 8 - 1; uint32_t done = 0;
    while (tail < head) {
        uint32_t size = (uint32_t)s->ring[tail / 8 & mask];
        if (done + size > bytes) break;
        for (uint32_t i = 0; i < size / 8; i++) buffer[done / 8 + i] = s->ring[(tail / 8 + i) & mask];
        done += size; tail += size;
    }
    atomic_store_explicit(&s->tail, tail, memory_order_release);
    return done;
}

EXPORT void dpp_sampler_stop(sampler_t *s, stats_t *stats) {
    atomic_store(&s->stop, 1);
    pthread_join(s->thread, 0);
    atomic_store(&s->watcher_stop, 1);
    pthread_join(s->watcher, 0);
    *stats = s->stats;
}

EXPORT void dpp_sampler_free(sampler_t *s) { free(s->ring); free(s->known); free(s); }
