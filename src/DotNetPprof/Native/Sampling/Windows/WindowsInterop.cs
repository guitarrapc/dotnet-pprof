using System.Runtime.InteropServices;

namespace DotNetPprof.Native.Sampling.Windows;

/// <summary>The Windows calls of the sampler (kernel32), and its native loop (native/dotnet_pprof_sampler.c).</summary>
internal static unsafe partial class WindowsInterop
{
    public const string SamplerLibrary = "dotnet_pprof_sampler";

    public const uint ThreadSuspendResume = 0x0002, ThreadGetContext = 0x0008, ThreadQueryLimitedInformation = 0x0800;
    public const uint ProcessQueryInformation = 0x0400, ProcessVmRead = 0x0010;
    public const uint PssCaptureThreads = 0x80;
    public const int PssWalkThreads = 3;
    public const int PssThreadEntrySize = 120, PssThreadEntryThreadId = 20, PssThreadEntryFlags = 104; // PSS_THREAD_ENTRY, 64-bit
    public const int ErrorNoMoreItems = 259;
    public const uint PssThreadTerminated = 1;
    public const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000, PageReadWrite = 0x04;

    [LibraryImport(SamplerLibrary)] public static partial uint dpp_sampler_run(NativeSampler* sampler);
    [LibraryImport(SamplerLibrary)] public static partial uint dpp_sampler_watch(NativeSampler* sampler, uint milliseconds);
    [LibraryImport(SamplerLibrary)] public static partial uint dpp_sampler_size();

    [LibraryImport("kernel32")] public static partial nint GetCurrentThread();
    [LibraryImport("kernel32")] public static partial nint GetCurrentProcess();
    [LibraryImport("kernel32")] public static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint OpenProcess(uint access, int inherit, uint processId);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint OpenThread(uint access, int inherit, uint threadId);
    [LibraryImport("kernel32")] public static partial uint SetThreadIdealProcessor(nint thread, uint processor);
    [LibraryImport("kernel32")] public static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32")] public static partial int QueryThreadCycleTime(nint thread, out ulong cycles);
    [LibraryImport("kernel32")] public static partial int QueryProcessCycleTime(nint process, out ulong cycles);
    [LibraryImport("kernel32")] public static partial int GetThreadTimes(nint thread, out long created, out long ended, out long kernel, out long user);
    [LibraryImport("kernel32")] public static partial void GetSystemTimeAsFileTime(out long time);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint CreateWaitableTimerExW(void* attributes, char* name, uint flags, uint access);
    [LibraryImport("kernel32", SetLastError = true)] public static partial void* VirtualAlloc(void* address, nuint size, uint type, uint protect);
    [LibraryImport("kernel32")] public static partial int VirtualFree(void* address, nuint size, uint type);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int ReadProcessMemory(nint process, ulong address, void* buffer, nuint size, nuint* read);
    [LibraryImport("kernel32")] public static partial nuint VirtualQuery(void* address, MemoryInformation* info, nuint size);

    [LibraryImport("kernel32")] public static partial int PssCaptureSnapshot(nint process, uint flags, uint contextFlags, out nint snapshot);
    [LibraryImport("kernel32")] public static partial int PssFreeSnapshot(nint process, nint snapshot);
    [LibraryImport("kernel32")] public static partial int PssWalkMarkerCreate(nint allocator, out nint marker);
    [LibraryImport("kernel32")] public static partial int PssWalkMarkerFree(nint marker);
    [LibraryImport("kernel32")] public static partial int PssWalkSnapshot(nint snapshot, int kind, nint marker, byte* buffer, int length);

    /// <summary>A timer that ends within about half a millisecond of its time (Windows 10 1803, Windows Server 2019), or 0.</summary>
    public static nint HighResolutionTimer()
    {
        const uint highResolution = 2, allAccess = 0x1F0003;
        return CreateWaitableTimerExW(null, null, highResolution, allAccess);
    }

    // Windows Server 2016 and Windows 10 1607 have it in KernelBase.dll only.
    private static readonly delegate* unmanaged[Stdcall]<nint, char**, int> s_getThreadDescription =
        (delegate* unmanaged[Stdcall]<nint, char**, int>)Export("GetThreadDescription", "kernel32.dll", "KernelBase.dll");

    /// <summary>The address of a function in the first of the libraries that has it, or 0.</summary>
    internal static nint Export(string function, params ReadOnlySpan<string> libraries)
    {
        foreach (var library in libraries)
            if (NativeLibrary.TryLoad(library, out var handle) && NativeLibrary.TryGetExport(handle, function, out var address)) return address;
        return 0;
    }

    /// <summary>The name that a thread was given, or null.</summary>
    public static string? ThreadName(nint handle)
    {
        char* text;
        if (s_getThreadDescription == null || s_getThreadDescription(handle, &text) < 0 || text == null) return null;
        try { return new string(text) is { Length: > 0 } name ? name : null; }
        finally { LocalFree((nint)text); }
    }

    /// <summary>
    /// Copies memory of this process. False, not an access violation, where it is not mapped (any more): code that was
    /// sampled a moment ago can be freed meanwhile (a dynamic method, an unloaded library).
    /// </summary>
    public static bool TryRead(ulong address, Span<byte> buffer)
    {
        nuint read;
        fixed (byte* p = buffer) return ReadProcessMemory(-1, address, p, (nuint)buffer.Length, &read) != 0 && read == (nuint)buffer.Length;
    }
}

/// <summary>MEMORY_BASIC_INFORMATION, 64-bit.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MemoryInformation
{
    public ulong Base, AllocationBase;
    public uint AllocationProtect, Partition;
    public ulong Size;
    public uint State, Protect, Type, Padding;
}

/// <summary>Slot in native/dotnet_pprof_sampler.c.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeSlot
{
    public const uint Free = 0, Live = 1, Retire = 2;
    public nint Thread;
    public uint State;
    public uint Tid;
    public ulong StackLow, StackHigh;
    public ulong SeenCycles;
    public ulong Woken;
}

/// <summary>Record in native/dotnet_pprof_sampler.c; the copied stack follows it.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeRecord
{
    public const uint Wrap = 0xFFFFFFFF;
    public const uint StackCut = 1, StackUnreadable = 2, NotStopped = 4;
    public uint Size;
    public uint Tid;
    public long Time;
    public ulong Cycles;
    public long Interval;
    public uint StackBytes;
    public uint Flags;
    public fixed ulong Registers[17]; // Rax, Rcx, Rdx, Rbx, Rsp, Rbp, Rsi, Rdi, R8 .. R15, Rip
}

/// <summary>Sampler in native/dotnet_pprof_sampler.c.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeSampler
{
    public nint Stop;
    public nint WatchStop;
    public nint Data;
    public nint Timer;
    public NativeSlot* Slots;
    public byte* Ring;
    public ulong RingSize;
    public long Period;
    public uint MaxStack;
    public uint SlotCount;
    public uint Processors;
    public uint Stopping;
    public long CyclesPerMillisecond;
    public nint LockLoader, UnlockLoader;
    public ulong Written, Read;
    public nint Held;
    public ulong Holds;
    public ulong Ticks, Samples, Lost, Failed, Rescued, OffCpu;
    public ulong HeldTotal, HeldMax, WaitTotal, WaitMax, Busy, Woken;
}
