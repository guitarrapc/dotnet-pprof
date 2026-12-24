// Prototype: samples the threads of this process on macOS by stopping one thread at a time for a few microseconds.
//
// The one rule: between thread_suspend and thread_resume this code calls nothing that can take a lock in user space
// (no malloc, no Objective-C, no pthread, no logging, no lazily bound symbol). The stopped thread may hold any of them.
// What runs there: four Mach calls (system calls, no lock of ours) and plain reads of the stopped thread's stack, inside
// the bounds that the kernel gives for it in the same window.
// The sampler is a plain pthread that the .NET runtime does not know: a GC never waits for it and never stops it.
#include <mach/mach.h>
#include <mach/mach_time.h>
#include <mach/mach_vm.h>
#include <mach/thread_policy.h>
#include <pthread.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#define EXPORT __attribute__((visibility("default")))
#define MAX_FRAMES 1000
#define COPY_BYTES 32768
#define FLAG_RUNNING 1u   // the thread was running or ready to run; else it waited and only its CPU time is reported
#define FLAG_TRUNCATED 2u // the frame chain left the known stack or was too long
#define FLAG_LINK 4u      // the last address is the link register (arm64)

enum { MODE_SUSPEND = 0, MODE_OPTIMISTIC = 1 };

typedef struct { uint32_t bytes, flags; uint64_t tid, time, cpu; uint64_t frames[]; } record_t;

typedef struct {
    uint64_t ticks, samples, waits, lost, failed;
    uint64_t window_total_ns, window_max_ns, window_over_100us, window_over_1ms;
    uint64_t sampler_cpu_ns, late_max_ns, elapsed_ns, listed, stale_cpu_ns, skipped;
} stats_t;

typedef struct { thread_t port; uint64_t tid, cpu; int seen, quiet; } known_t;

typedef struct {
    pthread_t thread;
    _Atomic int stop;
    int mode, realtime;
    uint32_t period_us;
    uint8_t *ring; uint64_t ring_size;
    _Atomic uint64_t head, tail;
    known_t *known; int count, capacity;
    stats_t stats;
    uint64_t scratch[MAX_FRAMES + 2];
    uint64_t copy[COPY_BYTES / 8]; // of the stack of a thread that runs on
} sampler_t;

static mach_timebase_info_data_t s_timebase;
static inline uint64_t to_ns(uint64_t t) { return t * s_timebase.numer / s_timebase.denom; }
static inline uint64_t from_ns(uint64_t t) { return t * s_timebase.denom / s_timebase.numer; }

static inline uint64_t strip(uint64_t address) { return address & 0x00007FFFFFFFFFFFull; } // pointer authentication bits (arm64e system code)

static int thread_cpu(thread_t port, uint64_t *cpu, int *running) {
    thread_extended_info_data_t info;
    mach_msg_type_number_t n = THREAD_EXTENDED_INFO_COUNT;
    if (thread_info(port, THREAD_EXTENDED_INFO, (thread_info_t)&info, &n) != KERN_SUCCESS) return 0;
    *cpu = info.pth_user_time + info.pth_system_time;
    *running = info.pth_run_state == TH_STATE_RUNNING;
    return 1;
}

// Everything in here may run while the thread is stopped.
__attribute__((noinline)) static int read_thread(sampler_t *s, thread_t port, uint32_t *flags, uint64_t *cpu) {
#if defined(__arm64__)
    arm_thread_state64_t state;
    mach_msg_type_number_t n = ARM_THREAD_STATE64_COUNT;
    if (thread_get_state(port, ARM_THREAD_STATE64, (thread_state_t)&state, &n) != KERN_SUCCESS) return 0;
    uint64_t pc = arm_thread_state64_get_pc(state), fp = arm_thread_state64_get_fp(state), sp = arm_thread_state64_get_sp(state), lr = arm_thread_state64_get_lr(state);
#else
    x86_thread_state64_t state;
    mach_msg_type_number_t n = x86_THREAD_STATE64_COUNT;
    if (thread_get_state(port, x86_THREAD_STATE64, (thread_state_t)&state, &n) != KERN_SUCCESS) return 0;
    uint64_t pc = state.__rip, fp = state.__rbp, sp = state.__rsp;
#endif
    int ignored;
    thread_cpu(port, cpu, &ignored); // exact now: the thread is off the core

    int count = 0;
    s->scratch[count++] = strip(pc);
    mach_vm_address_t start = sp; mach_vm_size_t size = 0;
    vm_region_basic_info_data_64_t region; mach_msg_type_number_t rn = VM_REGION_BASIC_INFO_COUNT_64; mach_port_t object = MACH_PORT_NULL;
    if (mach_vm_region(mach_task_self(), &start, &size, VM_REGION_BASIC_INFO_64, (vm_region_info_t)&region, &rn, &object) == KERN_SUCCESS &&
        start <= sp && (region.protection & VM_PROT_READ)) {
        uint64_t end = start + size, low = sp, copied = 0, copied_end = 0;
        while (count < MAX_FRAMES) {
            if (fp == 0) break;
            if (fp < low || (fp & 7) || fp + 16 > end) { *flags |= FLAG_TRUNCATED; break; }
            const volatile uint64_t *at = (const volatile uint64_t *)fp;
            if (s->mode == MODE_OPTIMISTIC) { // the thread may end and its stack go away: the kernel reads it
                if (fp < copied || fp + 16 > copied_end) {
                    uint64_t from = copied_end == 0 ? sp & ~7ull : fp; mach_vm_size_t want = end - from < COPY_BYTES ? end - from : COPY_BYTES, got = 0;
                    if (fp + 16 > from + want) from = fp, want = end - from < COPY_BYTES ? end - from : COPY_BYTES;
                    if (mach_vm_read_overwrite(mach_task_self(), from, want, (mach_vm_address_t)s->copy, &got) != KERN_SUCCESS || got != want) { *flags |= FLAG_TRUNCATED; break; }
                    copied = from; copied_end = from + want;
                }
                at = s->copy + (fp - copied) / 8;
            }
            uint64_t next = at[0], ret = strip(at[1]);
            if (ret == 0) break; // the first frame of the thread
            s->scratch[count++] = ret;
            low = fp + 16;
            fp = next;
        }
        if (count == MAX_FRAMES) *flags |= FLAG_TRUNCATED;
    } else *flags |= FLAG_TRUNCATED;
#if defined(__arm64__)
    s->scratch[count++] = strip(lr);
    *flags |= FLAG_LINK;
#endif
    return count;
}

// Not in the window: a system call that also answers when the code is gone.
static int behind_system_call(uint64_t pc) {
#if defined(__arm64__)
    uint32_t code = 0; const uint32_t call = 0xD4001001u; // svc #0x80
#else
    uint16_t code = 0; const uint16_t call = 0x050Fu; // syscall
#endif
    mach_vm_size_t got = 0;
    return mach_vm_read_overwrite(mach_task_self(), pc - sizeof code, sizeof code, (mach_vm_address_t)&code, &got) == KERN_SUCCESS && code == call;
}

static void emit(sampler_t *s, uint32_t flags, uint64_t tid, uint64_t time, uint64_t cpu, int frames) {
    uint32_t bytes = (uint32_t)(sizeof(record_t) + frames * 8);
    uint64_t head = atomic_load_explicit(&s->head, memory_order_relaxed), tail = atomic_load_explicit(&s->tail, memory_order_acquire);
    if (s->ring_size - (head - tail) < bytes) { s->stats.lost++; return; }
    record_t r = { bytes, flags, tid, time, cpu };
    const uint64_t *parts[2] = { (const uint64_t *)&r, s->scratch };
    size_t words[2] = { sizeof(record_t) / 8, (size_t)frames };
    uint64_t *ring = (uint64_t *)s->ring, mask = s->ring_size / 8 - 1, at = head / 8;
    for (int p = 0; p < 2; p++) for (size_t i = 0; i < words[p]; i++) ring[at++ & mask] = parts[p][i];
    atomic_store_explicit(&s->head, head + bytes, memory_order_release);
}

static void list_threads(sampler_t *s, thread_t self) {
    thread_act_array_t ports; mach_msg_type_number_t count;
    if (task_threads(mach_task_self(), &ports, &count) != KERN_SUCCESS) return;
    s->stats.listed++;
    for (int i = 0; i < s->count; i++) s->known[i].seen = 0;
    for (mach_msg_type_number_t i = 0; i < count; i++) {
        int found = 0;
        for (int k = 0; k < s->count; k++) if (s->known[k].port == ports[i]) { s->known[k].seen = 1; found = 1; break; }
        thread_identifier_info_data_t id; mach_msg_type_number_t n = THREAD_IDENTIFIER_INFO_COUNT;
        if (found || ports[i] == self || thread_info(ports[i], THREAD_IDENTIFIER_INFO, (thread_info_t)&id, &n) != KERN_SUCCESS) {
            mach_port_deallocate(mach_task_self(), ports[i]);
            continue;
        }
        if (s->count == s->capacity) { s->capacity *= 2; s->known = realloc(s->known, s->capacity * sizeof(known_t)); } // nothing is stopped here
        uint64_t cpu = 0; int running;
        if (s->stats.listed == 1) thread_cpu(ports[i], &cpu, &running); // threads that begin later count from 0
        s->known[s->count++] = (known_t){ ports[i], id.thread_id, cpu, 1, 0 }; // keeps the right, so the name is not reused
        if (s->stats.listed == 1) emit(s, 0, id.thread_id, to_ns(mach_absolute_time()), cpu, 0);
    }
    vm_deallocate(mach_task_self(), (vm_address_t)ports, count * sizeof(thread_t));
    for (int i = 0; i < s->count;) {
        if (s->known[i].seen) { i++; continue; }
        mach_port_deallocate(mach_task_self(), s->known[i].port);
        s->known[i] = s->known[--s->count];
    }
}

// ln(u) for u = (random + 1) / 2^32, without libm: ln(2^-n * m) with m in [1, 2).
static double log_uniform(uint32_t random) {
    uint64_t v = (uint64_t)random + 1; int bit = 63 - __builtin_clzll(v);
    double m = (double)v / (double)(1ull << bit), t = (m - 1) / (m + 1), t2 = t * t;
    return 2 * t * (1 + t2 * (1.0 / 3 + t2 * (1.0 / 5 + t2 * (1.0 / 7 + t2 / 9)))) + (bit - 32) * 0.693147180559945;
}

static void *run(void *arg) {
    sampler_t *s = arg;
    pthread_setname_np("dotnet-pprof sampler");
    sigset_t all; sigfillset(&all); pthread_sigmask(SIG_BLOCK, &all, NULL); // no handler of the app runs on this thread, least of all in the window
    thread_t self = pthread_mach_thread_np(pthread_self());
    if (s->realtime) {
        thread_time_constraint_policy_data_t p = { (uint32_t)from_ns(s->period_us * 1000ull), (uint32_t)from_ns(200000), (uint32_t)from_ns(500000), 1 };
        thread_policy_set(self, THREAD_TIME_CONSTRAINT_POLICY, (thread_policy_t)&p, THREAD_TIME_CONSTRAINT_POLICY_COUNT);
    } else pthread_set_qos_class_self_np(QOS_CLASS_USER_INTERACTIVE, 0);

    uint64_t began = mach_absolute_time(), next = began, listed = 0;
    uint32_t random = 2463534242u; double average = 0;
    while (!atomic_load_explicit(&s->stop, memory_order_relaxed)) {
        uint64_t now = mach_absolute_time();
        if (listed == 0 || to_ns(now - listed) >= 10000000) { list_threads(s, self); listed = now; }
        for (int i = 0; i < s->count; i++) {
            known_t *k = &s->known[i];
            uint64_t before; int running;
            // A thread that did nothing for a while is looked at in one of 8 ticks, chosen at random: that a program has
            // hundreds of waiting threads must not cost much. Its samples get fewer when it wakes up, not wrong.
            if (k->quiet >= 16) {
                random ^= random << 13; random ^= random >> 17; random ^= random << 5;
                if (random & 0x700) continue;
            }
            if (!thread_cpu(k->port, &before, &running)) continue;
            k->quiet = running || before != k->cpu ? 0 : k->quiet + 1;
            if (!running) {
                if (before != k->cpu) { k->cpu = before; emit(s, 0, k->tid, to_ns(mach_absolute_time()), before, 0); s->stats.waits++; }
                continue;
            }
            uint32_t flags = FLAG_RUNNING; uint64_t cpu = before; int frames;
            uint64_t start = mach_absolute_time();
            if (s->mode == MODE_SUSPEND) {
                if (thread_suspend(k->port) != KERN_SUCCESS) { s->stats.failed++; continue; }
                frames = read_thread(s, k->port, &flags, &cpu);
                thread_resume(k->port);
            } else frames = read_thread(s, k->port, &flags, &cpu);
            uint64_t end = mach_absolute_time(), window = to_ns(end - start);
            if (frames == 0) { s->stats.failed++; continue; }
            // This very tick woke it: not a sample. The kernel lets timers of the app fire together with ours, so these are
            // many, always at the start of their work. Nor one that was woken and did not run yet: its stack is that of the
            // wait. (Its CPU time stands still and it is just behind a system call. One that stands still elsewhere lost its
            // core, maybe to this thread: its stack is where it used its time.) The CPU time stays for its next sample.
            if (cpu - k->cpu <= to_ns(end - now) || (cpu == before && behind_system_call(s->scratch[0]))) { s->stats.skipped++; continue; }
            s->stats.samples++;
            s->stats.stale_cpu_ns += cpu - before;
            s->stats.window_total_ns += window;
            if (window > s->stats.window_max_ns) s->stats.window_max_ns = window;
            if (window > 100000) s->stats.window_over_100us++;
            if (window > 1000000) s->stats.window_over_1ms++;
            k->cpu = cpu;
            emit(s, flags, k->tid, to_ns(start), cpu, frames);
        }
        s->stats.ticks++;
        // The time to the next tick is random (exponential, at most 4 periods): then it says nothing about where in its work
        // a thread is, also when the thread was woken by this very tick. The period grows so that the ticks stay below 1/20 of a core.
        random ^= random << 13; random ^= random >> 17; random ^= random << 5;
        uint64_t cost = to_ns(mach_absolute_time() - now);
        average += ((double)cost - average) / 64;
        double period = s->period_us * 1000.0; if (average * 20 > period) period = average * 20;
        double wait = period * -log_uniform(random); if (wait > 4 * period) wait = 4 * period;
        next = now + from_ns((uint64_t)wait);
        now = mach_absolute_time();
        if (next > now) mach_wait_until(next);
        uint64_t late = mach_absolute_time() - next;
        if (to_ns(late) > s->stats.late_max_ns) s->stats.late_max_ns = to_ns(late);
    }
    int running;
    for (int i = 0; i < s->count; i++) { // the last CPU times
        uint64_t cpu;
        if (thread_cpu(s->known[i].port, &cpu, &running) && cpu != s->known[i].cpu) emit(s, 0, s->known[i].tid, to_ns(mach_absolute_time()), cpu, 0);
        mach_port_deallocate(mach_task_self(), s->known[i].port);
    }
    thread_cpu(self, &s->stats.sampler_cpu_ns, &running);
    s->stats.elapsed_ns = to_ns(mach_absolute_time() - began);
    return NULL;
}

EXPORT sampler_t *dpp_start(uint32_t period_us, uint32_t mode, uint32_t realtime) {
    mach_timebase_info(&s_timebase);
    sampler_t *s = calloc(1, sizeof *s);
    s->mode = (int)mode; s->realtime = (int)realtime; s->period_us = period_us;
    s->ring_size = 16 << 20; s->ring = malloc(s->ring_size);
    s->capacity = 256; s->known = malloc(s->capacity * sizeof(known_t));
    if (pthread_create(&s->thread, NULL, run, s) != 0) return NULL;
    return s;
}

EXPORT int32_t dpp_drain(sampler_t *s, uint64_t *buffer, int32_t bytes) {
    uint64_t tail = atomic_load_explicit(&s->tail, memory_order_relaxed), head = atomic_load_explicit(&s->head, memory_order_acquire);
    uint64_t *ring = (uint64_t *)s->ring, mask = s->ring_size / 8 - 1; int32_t done = 0;
    while (tail < head) {
        uint32_t n = (uint32_t)ring[tail / 8 & mask]; // bytes is the low half of the first word
        if (done + (int32_t)n > bytes) break;
        for (uint32_t i = 0; i < n / 8; i++) buffer[done / 8 + i] = ring[(tail / 8 + i) & mask];
        done += (int32_t)n; tail += n;
    }
    atomic_store_explicit(&s->tail, tail, memory_order_release);
    return done;
}

EXPORT void dpp_stop(sampler_t *s, stats_t *stats) { atomic_store(&s->stop, 1); pthread_join(s->thread, NULL); *stats = s->stats; }
EXPORT void dpp_free(sampler_t *s) { free(s->ring); free(s->known); free(s); }
