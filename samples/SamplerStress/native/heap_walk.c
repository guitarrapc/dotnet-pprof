// For SamplerStress only, not part of the library: what is in the native heaps of the process, and an end for a process
// that stands still. Both must not depend on the .NET runtime. A thread that holds the lock of a heap and comes back to
// managed code between two calls can be stopped there by the runtime (a GC, for one), and the thread of the runtime that
// stopped it can want that heap: nothing goes on then, and no managed thread can end the process either. Here the lock is
// taken and given back within one call, and the end is a thread that the runtime does not know.
//   build.sh makes dpp_heap_walk.dll from this file (clang, lld-link and llvm-dlltool 18, as for the sampler's DLL).
typedef unsigned char u8;
typedef unsigned short u16;
typedef unsigned int u32;
typedef unsigned long long u64;
#define WINAPI __attribute__((ms_abi))
#define EXPORT __declspec(dllexport)

// PROCESS_HEAP_ENTRY
typedef struct { void *data; u32 size; u8 overhead; u8 region; u16 flags; u64 rest[3]; } Entry;
#define ENTRY_BUSY 4

u32 WINAPI GetProcessHeaps(u32 count, void **heaps);
int WINAPI HeapLock(void *heap);
int WINAPI HeapUnlock(void *heap);
int WINAPI HeapWalk(void *heap, Entry *entry);
void *WINAPI CreateThread(void *security, u64 stack, u32 (WINAPI *start)(void *), void *argument, u32 flags, u32 *id);
void WINAPI Sleep(u32 milliseconds);
void *WINAPI GetCurrentProcess(void);
int WINAPI TerminateProcess(void *process, u32 code);

// The size and the address of every block in use, of all heaps; returns how many there are (at most capacity are written).
EXPORT u32 dpp_heap_walk(u32 *sizes, u64 *addresses, u32 capacity)
{
    void *heaps[256];
    u32 count = GetProcessHeaps(256, heaps), blocks = 0, i;
    if (count > 256) count = 256;
    for (i = 0; i < count; i++)
    {
        Entry entry;
        entry.data = 0;
        if (!HeapLock(heaps[i])) continue;
        while (HeapWalk(heaps[i], &entry))
        {
            if (!(entry.flags & ENTRY_BUSY)) continue;
            if (blocks < capacity) { sizes[blocks] = entry.size; addresses[blocks] = (u64)entry.data; }
            blocks++;
        }
        HeapUnlock(heaps[i]);
    }
    return blocks;
}

// Who allocates the blocks of one size: the callers of RtlAllocateHeap of ntdll.dll are led here (SamplerStress writes this
// function into the import tables of the modules), and for a block of that size the return addresses are kept, in a table
// that the address of the block leads to. A block at the same place in the table replaces the one before it.
#define TRACE_FRAMES 11
#define TRACE_BITS 17
typedef struct { void *block; void *frames[TRACE_FRAMES]; } Trace;
static Trace traces[1 << TRACE_BITS];
static void *(WINAPI *allocate)(void *heap, u32 flags, u64 size);
static u64 traced_size;
u16 WINAPI RtlCaptureStackBackTrace(u32 skip, u32 count, void **frames, u32 *hash);

EXPORT void *WINAPI dpp_allocate(void *heap, u32 flags, u64 size)
{
    void *block = allocate(heap, flags, size);
    if (size == traced_size && block)
    {
        Trace *trace = &traces[((u64)block >> 4) * 0x9E3779B97F4A7C15ull >> (64 - TRACE_BITS)];
        u32 i;
        __atomic_store_n(&trace->block, 0, __ATOMIC_RELEASE);
        i = RtlCaptureStackBackTrace(1, TRACE_FRAMES, trace->frames, 0);
        for (; i < TRACE_FRAMES; i++) trace->frames[i] = 0;
        __atomic_store_n(&trace->block, block, __ATOMIC_RELEASE);
    }
    return block;
}

// Before dpp_allocate is written anywhere. Returns the table: 1 << 17 entries of 12 pointers, the block and its 11 callers.
EXPORT void *dpp_trace(void *rtl_allocate_heap, u64 size)
{
    allocate = (void *(WINAPI *)(void *, u32, u64))rtl_allocate_heap;
    traced_size = size;
    return traces;
}

// In the place of LdrLockLoaderLock, for a sampler that is to stop no thread: the lock is never given.
EXPORT int WINAPI dpp_never(u32 flags, u32 *disposition, u64 *cookie)
{
    (void)flags; (void)cookie;
    *disposition = 0;
    return -1;
}

// Threads that are stopped and let go on, and nothing else: is it this that changes how the runtime behaves? A thread that
// the runtime does not know goes through the given threads every period, and stops those that have run since the last time.
// what: 1 SuspendThread and ResumeThread, 2 with GetThreadContext between them, 3 as 2 and under the loader lock.
typedef struct
{
    void **threads;
    u64 *cycles;            // of each thread at the last look
    u32 count, period, what;
    volatile u32 stop, done;
    u64 stopped;
    int (WINAPI *lock_loader)(u32 flags, u32 *disposition, u64 *cookie);
    int (WINAPI *unlock_loader)(u32 flags, u64 cookie);
} Suspender;
u32 WINAPI SuspendThread(void *thread);
u32 WINAPI ResumeThread(void *thread);
int WINAPI GetThreadContext(void *thread, void *context);
int WINAPI QueryThreadCycleTime(void *thread, u64 *cycles);
static __attribute__((aligned(16))) u8 suspender_context[1232];

static u32 WINAPI suspend(void *argument)
{
    Suspender *s = (Suspender *)argument;
    while (!s->stop)
    {
        u32 i;
        Sleep(s->period);
        for (i = 0; i < s->count && !s->stop; i++)
        {
            u64 cycles = 0, cookie = 0;
            u32 disposition = 0;
            if (!QueryThreadCycleTime(s->threads[i], &cycles) || cycles == s->cycles[i]) continue;
            s->cycles[i] = cycles;
            if (s->what == 3 && (s->lock_loader(2, &disposition, &cookie) < 0 || disposition != 1)) continue;
            if (SuspendThread(s->threads[i]) != 0xFFFFFFFF)
            {
                if (s->what >= 2) { *(u32 *)(suspender_context + 0x30) = 0x100003; GetThreadContext(s->threads[i], suspender_context); }
                ResumeThread(s->threads[i]);
                s->stopped++;
            }
            if (s->what == 3) s->unlock_loader(0, cookie);
        }
    }
    s->done = 1;
    return 0;
}

EXPORT int dpp_suspend(Suspender *s)
{
    return CreateThread(0, 0, suspend, s, 0, 0) != 0;
}

static u32 end_after_milliseconds, end_code;

static u32 WINAPI end(void *argument)
{
    (void)argument;
    Sleep(end_after_milliseconds);
    TerminateProcess(GetCurrentProcess(), end_code);
    return 0;
}

// Ends the process with the code after the time, whatever its other threads do. Returns whether the thread was started.
EXPORT int dpp_end_after(u32 milliseconds, u32 code)
{
    end_after_milliseconds = milliseconds;
    end_code = code;
    return CreateThread(0, 0, end, 0, 0, 0) != 0;
}
