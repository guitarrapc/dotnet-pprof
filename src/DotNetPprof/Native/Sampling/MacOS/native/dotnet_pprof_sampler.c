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
// No Apple SDK: the few declarations are in macos_abi.h, and scripts/build-native-macos.sh compiles it on any OS.
#include <stdatomic.h>
#include "macos_abi.h"

#define EXPORT __attribute__((visibility("default")))
#define SYS_BSDTHREAD_TERMINATE 361
#define MAX_FRAMES 1000
#define STACK_BYTES 16384 // of a stack, copied at once
#define RING_BYTES (16u << 20)
#define LIST_NANOS 10000000 // between two lists of the threads, up to 5 times this when a list takes long
#define MAX_PERIOD_NANOS 30000000 // between two ticks on average, whatever they cost: with fewer, long functions get lost
#define QUIET_NANOS 200000000 // a thread that waits for longer is looked at seldom
#define AWAKE_NANOS 20000000 // a thread that is looked at seldom and has worked for so long is looked at in every tick again

enum {
    FLAG_RUNNING = 1,   // a sample. Without it (and the two below): the thread waits, and used this CPU time before
    FLAG_TRUNCATED = 2, // the callers are missing from the last frame on
    FLAG_LINK = 4,      // the last address is the link register (arm64)
    FLAG_NAME = 8,      // not a stack: the name of the thread, 64 bytes
    FLAG_ENDED = 16,    // the thread is gone
};

typedef struct { uint32_t bytes, flags; uint64_t tid, time, cpu; uint64_t frames[]; } record_t; // 32 bytes, then the frames, leaf first

// Read by the managed side after the stop (MacInterop.SamplerStatistics).
typedef struct {
    uint64_t ticks, samples, lost, failed, skipped;
    uint64_t held_total_ns, held_max_ns; // how long a thread was suspended
    uint64_t wait_max_ns; // how long it took a thread to stop: one that is ready to run needs a core for it first
    uint64_t cpu_ns, elapsed_ns, most_threads, unlisted;
} stats_t;

typedef struct {
    dpp_port port; int seen, seldom, main;
    uint64_t worked, awake, tid, cpu, name[8];
    uint64_t handle;    // what pthread keeps in a register of this thread: a place just above its stack
    uint64_t low, high; // its stack; 0: not known yet
    int foreign;        // a stack that pthread did not make: only the kernel may read it
} known_t;

typedef struct {
    dpp_pthread thread;
    _Atomic int stop;
    _Atomic dpp_port port;
    uint32_t period_ns;
    uint64_t *ring;
    _Atomic uint64_t head, tail; // bytes written and read, ever
    known_t *known; uint32_t count, capacity;
    stats_t stats;
    uint64_t scratch[MAX_FRAMES + 2];
    uint64_t stack[STACK_BYTES / 8];
} sampler_t;

static dpp_timebase s_timebase;
static inline uint64_t to_ns(uint64_t t) { return t * s_timebase.numer / s_timebase.denom; }
static inline uint64_t from_ns(uint64_t t) { return t * s_timebase.denom / s_timebase.numer; }
static inline uint64_t now_ns(void) { return to_ns(mach_absolute_time()); }

// Without the signature that arm64e system code puts into the high bits of a return address.
static inline uint64_t strip(uint64_t address) { return address & 0x00007FFFFFFFFFFFull; }

static int look(dpp_port port, dpp_thread_extended_info *info, uint64_t *cpu) {
    uint32_t n = DPP_COUNT(*info, int32_t);
    if (thread_info(port, DPP_THREAD_EXTENDED_INFO, (int32_t *)info, &n) != 0) return 0;
    *cpu = info->user_time + info->system_time;
    return 1;
}

typedef struct { uint64_t pc, lr, fp, sp, call; } registers_t; // call: the number of the last system call, if it is still there

static int get_registers(dpp_port port, registers_t *r) {
#if defined(__aarch64__)
    dpp_arm_thread_state64 state;
    uint32_t n = DPP_COUNT(state, uint32_t);
    if (thread_get_state(port, DPP_ARM_THREAD_STATE64, (uint32_t *)&state, &n) != 0) return 0;
    *r = (registers_t){ state.pc, state.lr, state.fp, state.sp, state.x[16] };
#else
    dpp_x86_thread_state64 state;
    uint32_t n = DPP_COUNT(state, uint32_t);
    if (thread_get_state(port, DPP_X86_THREAD_STATE64, (uint32_t *)&state, &n) != 0) return 0;
    *r = (registers_t){ state.rip, 0, state.rbp, state.rsp, state.rax & 0xFFFFFF };
#endif
    return 1;
}

// Where the stack of a thread is. Nothing is suspended here: the kernel's map of the memory has a lock, and a thread
// that has it can wait long for a core when the machine is crowded.
static void find_stack(known_t *k) {
    registers_t r;
    if (!get_registers(k->port, &r)) return;
    uint64_t start = r.sp, size = 0;
    dpp_vm_region_basic_info_64 region; uint32_t n = DPP_COUNT(region, int32_t); dpp_port object = 0;
    if (mach_vm_region(mach_task_self_, &start, &size, DPP_VM_REGION_BASIC_INFO_64, (int32_t *)&region, &n, &object) != 0 ||
        start > r.sp || !(region.protection & DPP_VM_PROT_READ)) return;
    k->low = start;
    k->high = start + size;
    int own = k->handle > r.sp && k->handle < k->high;
    if (own) k->high = k->handle & ~7ull;
    k->foreign = !own && !k->main;
}

uint64_t g_longest, g_blocked, g_t_cpu, g_t_sys; int g_longest_pri, g_longest_policy; EXPORT uint64_t dpp_longest(void) { uint64_t v = (uint64_t)g_longest_pri | (uint64_t)g_longest_policy << 16 | (g_longest / 1000) << 32; g_longest = 0; return v; }
uint64_t g_stage[8]; EXPORT uint64_t *dpp_stages(void) { return g_stage; }
int g_old; EXPORT int *dpp_old(void) { return &g_old; }
static uint64_t mark(int stage, uint64_t since) { uint64_t now = mach_absolute_time(), d = to_ns(now - since); if (d > g_stage[stage]) g_stage[stage] = d; return now; }

// Runs while the thread is suspended: see the rule above. The frames go to s->scratch; returns how many, 0 for none.
__attribute__((noinline)) static uint32_t read_thread(sampler_t *s, known_t *k, uint32_t *flags, uint64_t *cpu) {
    dpp_thread_extended_info info; uint64_t cpu0 = 0, sys0 = 0; // TEMPORARY: does the thread run while its registers are asked for
    if (look(k->port, &info, &cpu0)) sys0 = info.system_time;
    uint64_t t = mach_absolute_time();
    registers_t r;
    if (!get_registers(k->port, &r)) return 0;
    t = mark(0, t);
    if (!look(k->port, &info, cpu)) return 0; // exact now: the thread is off the core
    g_t_cpu = *cpu - cpu0; g_t_sys = info.system_time - sys0;
    t = mark(1, t);
    if (r.call == SYS_BSDTHREAD_TERMINATE) return 0; // it is ending: the kernel may have taken its stack already

    uint32_t count = 0;
    s->scratch[count++] = strip(r.pc);
    uint64_t low = r.sp, high = k->high, fp = r.fp, from = 0, to = 0; // s->stack has what is at [from, to)
    if (g_old == 1) {
        uint64_t start = r.sp, size = 0;
        dpp_vm_region_basic_info_64 region; uint32_t n = DPP_COUNT(region, int32_t); dpp_port object = 0;
        mach_vm_region(mach_task_self_, &start, &size, DPP_VM_REGION_BASIC_INFO_64, (int32_t *)&region, &n, &object);
        t = mark(2, t);
    }
    if (r.sp >= k->low && r.sp < high) {
        while (count < MAX_FRAMES) {
            if (fp == 0) break;
            if (fp < low || (fp & 7) || fp >= high || high - fp < 16) { *flags |= FLAG_TRUNCATED; break; }
            const uint64_t *at = (const uint64_t *)(uintptr_t)fp;
            if (k->foreign || g_old == 1) {
                if (fp < from || fp + 16 > to) {
                    from = fp - (r.sp & ~7ull) < STACK_BYTES - 16 ? r.sp & ~7ull : fp;
                    uint64_t want = high - from < STACK_BYTES ? high - from : STACK_BYTES, got = 0;
                    to = from + want;
                    uint64_t t2 = mach_absolute_time();
                    if (mach_vm_read_overwrite(mach_task_self_, from, want, (uint64_t)(uintptr_t)s->stack, &got) != 0 || got != want) { *flags |= FLAG_TRUNCATED; break; }
                    mark(3, t2);
                }
                at = s->stack + (fp - from) / 8;
            }
            uint64_t next = at[0], ret = strip(at[1]);
            if (ret == 0) break; // the first frame of the thread
            s->scratch[count++] = ret;
            low = fp + 16;
            fp = next;
        }
        if (count == MAX_FRAMES) *flags |= FLAG_TRUNCATED;
    } else { // on another stack, as a signal handler is
        *flags |= FLAG_TRUNCATED;
        k->high = 0;
    }
    mark(4, t);
#if defined(__aarch64__)
    s->scratch[count++] = strip(r.lr);
    *flags |= FLAG_LINK;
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
        if (k < was || ports[i] == self || thread_info(ports[i], DPP_THREAD_IDENTIFIER_INFO, (int32_t *)&id, &n) != 0) {
            mach_port_deallocate(mach_task_self_, ports[i]);
            continue;
        }
        if (s->count == s->capacity) { // nothing is suspended here
            known_t *more = realloc(s->known, 2ull * s->capacity * sizeof(known_t));
            if (more == 0) { s->stats.unlisted++; mach_port_deallocate(mach_task_self_, ports[i]); continue; }
            s->known = more; s->capacity *= 2;
        }
        known_t *fresh = &s->known[s->count++]; // it keeps the right to the port, so that the name is not used again
        *fresh = (known_t){ .port = ports[i], .seen = 1, .tid = id.thread_id, .worked = mach_absolute_time(), .handle = id.thread_handle, .main = first && i == 0 };
        dpp_thread_extended_info info; uint64_t cpu;
        if (first && look(ports[i], &info, &cpu)) { // one that begins later counts from 0
            fresh->cpu = cpu;
            emit(s, 0, id.thread_id, now_ns(), cpu, 0, 0);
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
        if (emit(s, 0, k->tid, now_ns(), before, 0, 0)) k->cpu = before;
        return;
    }
    if (k->high == 0) find_stack(k);
    uint32_t flags = FLAG_RUNNING; uint64_t cpu = before;
    dpp_thread_extended_info mine; uint64_t mine_before = 0, mine_after = 0; // TEMPORARY
    look(atomic_load(&s->port), &mine, &mine_before);
    uint64_t start = mach_absolute_time();
    if (thread_suspend(k->port) != 0) { s->stats.failed++; return; }
    uint64_t stopped = mach_absolute_time();
    uint32_t frames = read_thread(s, k, &flags, &cpu);
    uint64_t t = mach_absolute_time();
    thread_resume(k->port);
    mark(5, t);
    uint64_t end = mach_absolute_time(), held = to_ns(end - stopped), wait = to_ns(stopped - start);
    s->stats.held_total_ns += held;
    look(atomic_load(&s->port), &mine, &mine_after);
    if (200 - (uint64_t)mine.curpri > g_stage[6]) g_stage[6] = 200 - (uint64_t)mine.curpri;
    if (held > g_longest) { g_longest = held; g_stage[2] = g_t_cpu; g_stage[3] = g_t_sys; g_stage[7] = mine_after - mine_before; g_longest_pri = mine.curpri; g_longest_policy = mine.policy; }
    // A short real wait now and then: a real-time thread that computes for long without one loses its priority.
    if (g_old == 2 && to_ns(end - g_blocked) > 1000000) { mach_wait_until(end + from_ns(20000)); g_blocked = mach_absolute_time(); }
    if (held > s->stats.held_max_ns) s->stats.held_max_ns = held;
    if (wait > s->stats.wait_max_ns) s->stats.wait_max_ns = wait;
    if (frames == 0) { s->stats.failed++; return; }
    // This very tick woke it: not a sample. The kernel lets timers of the app fire together with ours, so these are many,
    // always at the start of their work. Nor one that was woken and has not run yet: its stack is that of the wait. (Its
    // CPU time stands still and it is just behind a system call. One that stands still elsewhere lost its core, maybe to
    // this thread, and its stack is where it used its time.) The CPU time stays for the thread's next sample.
    if (cpu - k->cpu <= to_ns(end - tick) || (cpu == before && behind_system_call(s->scratch[0]))) { s->stats.skipped++; return; }
    if (!emit(s, flags, k->tid, to_ns(start), cpu, s->scratch, frames)) return; // the time goes to the next sample
    s->stats.samples++;
    k->cpu = cpu;
}

static void *run(void *argument) {
    sampler_t *s = argument;
    pthread_setname_np("dotnet-pprof sampler");
    const uint32_t all = ~0u;
    pthread_sigmask(DPP_SIG_BLOCK, &all, 0); // no handler of the app runs on this thread, least of all in the window
    dpp_port self = pthread_mach_thread_np(pthread_self()); // the pthread's own right, not one to give back
    atomic_store(&s->port, self);
    // Real time, as audio threads have it: the thread runs when its time comes, also when every core is busy.
    dpp_time_constraint_policy policy = { (uint32_t)from_ns(s->period_ns), (uint32_t)from_ns(200000), (uint32_t)from_ns(500000), 1 };
    thread_policy_set(self, DPP_THREAD_TIME_CONSTRAINT_POLICY, (int32_t *)&policy, DPP_COUNT(policy, int32_t));

    uint64_t began = mach_absolute_time(), listed = 0, list_every = LIST_NANOS;
    uint32_t random = (uint32_t)began | 1;
    uint64_t due = 0; // when the timer was to fire; this thread may run only some time after it did
    double average = 0; // the CPU time of a tick
    dpp_thread_extended_info info; uint64_t cpu, own = 0;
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
        if (next > mach_absolute_time()) { due = next; mach_wait_until(next); }
    }
    for (uint32_t i = 0; i < s->count; i++) { // the last CPU times
        known_t *k = &s->known[i];
        if (look(k->port, &info, &cpu)) {
            name_thread(s, k, &info);
            if (cpu != k->cpu) emit(s, 0, k->tid, now_ns(), cpu, 0, 0);
        }
        mach_port_deallocate(mach_task_self_, k->port);
    }
    if (look(self, &info, &cpu)) s->stats.cpu_ns = cpu;
    s->stats.elapsed_ns = to_ns(mach_absolute_time() - began);
    return 0;
}

// What the managed side has to agree on: the size of the statistics.
EXPORT uint32_t dpp_sampler_size(void) { return sizeof(stats_t); }

EXPORT sampler_t *dpp_sampler_start(uint32_t period_ns) {
    mach_timebase_info(&s_timebase);
    sampler_t *s = calloc(1, sizeof *s);
    if (s == 0) return 0;
    s->period_ns = period_ns;
    s->capacity = 256;
    s->ring = malloc(RING_BYTES);
    s->known = malloc(s->capacity * sizeof(known_t));
    if (s->ring != 0 && s->known != 0 && pthread_create(&s->thread, 0, run, s) == 0) return s;
    free(s->ring); free(s->known); free(s);
    return 0;
}

// The CPU time that the sampler itself has used so far.
EXPORT uint64_t dpp_sampler_cpu(sampler_t *s) {
    dpp_thread_extended_info info; uint64_t cpu; dpp_port port = atomic_load(&s->port);
    return port != 0 && look(port, &info, &cpu) ? cpu : 0;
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
    *stats = s->stats;
}

EXPORT void dpp_sampler_free(sampler_t *s) { free(s->ring); free(s->known); free(s); }
