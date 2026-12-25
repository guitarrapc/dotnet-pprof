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
