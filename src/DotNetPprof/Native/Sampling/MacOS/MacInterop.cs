using System.Runtime.InteropServices;

namespace DotNetPprof.Native.Sampling.MacOS;

/// <summary>The macOS calls of the sampler (libSystem), and its native loop (native/dotnet_pprof_sampler.c).</summary>
internal static unsafe partial class MacInterop
{
    public const string SamplerLibrary = "dotnet_pprof_sampler";
    private const string LibSystem = "libSystem";

    [LibraryImport(SamplerLibrary)] public static partial uint dpp_sampler_size();
    [LibraryImport(SamplerLibrary)] public static partial nint dpp_sampler_start(uint periodNanos);
    /// <summary>For tests: the loop looks at the threads for the first time only after the delay.</summary>
    [LibraryImport(SamplerLibrary)] public static partial nint dpp_sampler_start_delayed(uint periodNanos, uint delayNanos);
    [LibraryImport(SamplerLibrary)] public static partial ulong dpp_sampler_cpu(nint sampler);
    [LibraryImport(SamplerLibrary)] public static partial ulong dpp_sampler_lost(nint sampler);
    [LibraryImport(SamplerLibrary)] public static partial uint dpp_sampler_threads(ulong* pairs, uint capacity);
    [LibraryImport(SamplerLibrary)] public static partial uint dpp_sampler_read(nint sampler, ulong* buffer, uint bytes);
    [LibraryImport(SamplerLibrary)] public static partial void dpp_sampler_stop(nint sampler, SamplerStatistics* statistics);
    [LibraryImport(SamplerLibrary)] public static partial void dpp_sampler_free(nint sampler);

    [LibraryImport(LibSystem)] private static partial int mach_vm_read_overwrite(uint task, ulong address, ulong size, ulong data, out ulong outSize);
    [LibraryImport(LibSystem)] private static partial int getrusage(int who, long* usage);
    [LibraryImport(LibSystem, StringMarshalling = StringMarshalling.Utf8)] private static partial int sysctlbyname(string name, int* value, nuint* size, nint newValue, nuint newSize);
    [LibraryImport(LibSystem)] private static partial int dladdr(ulong address, DlInfo* info);
    [LibraryImport(LibSystem)] public static partial nint _dyld_get_image_header(uint index);

    [StructLayout(LayoutKind.Sequential)]
    private struct DlInfo { public byte* File; public ulong Base; public byte* Name; public ulong Address; }

    // mach_task_self() is a macro for this variable.
    private static readonly Lazy<uint> s_task = new(() => *(uint*)NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "mach_task_self_"));

    /// <summary>Copies memory of this process. False, not a crash, where it is not mapped (any more).</summary>
    public static bool TryRead(ulong address, Span<byte> destination)
    {
        fixed (byte* p = destination)
            return mach_vm_read_overwrite(s_task.Value, address, (ulong)destination.Length, (ulong)p, out var read) == 0 && read == (ulong)destination.Length;
    }

    /// <summary>The CPU time of this process, user and kernel, the threads that ended included.</summary>
    public static long ProcessCpuNanos()
    {
        var usage = stackalloc long[18]; // struct rusage: ru_utime and ru_stime first, each in seconds and (32 bits) microseconds
        if (getrusage(0, usage) != 0) return 0;
        return (usage[0] + usage[2]) * 1_000_000_000 + ((int)usage[1] + (long)(int)usage[3]) * 1000;
    }

    /// <summary>An x64 process on Apple silicon.</summary>
    public static bool IsTranslated
    {
        get
        {
            var value = 0;
            nuint size = sizeof(int);
            return sysctlbyname("sysctl.proc_translated", &value, &size, 0, 0) == 0 && value == 1;
        }
    }

    /// <summary>The loaded image (executable or library) that the address is in.</summary>
    public static bool TryFindImage(ulong address, out string file, out ulong start)
    {
        DlInfo info;
        (file, start) = ("", 0);
        if (dladdr(address, &info) == 0 || info.File == null) return false;
        (file, start) = (Marshal.PtrToStringUTF8((nint)info.File)!, info.Base);
        return file.Length > 0;
    }
}

/// <summary>The native sampler's statistics (stats_t).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SamplerStatistics
{
    public ulong Ticks, Samples, Lost, Failed, Skipped;
    /// <summary>How long threads were suspended, together and at most.</summary>
    public ulong HeldTotalNanos, HeldMaxNanos;
    /// <summary>How long it took a thread to stop, at most: one that is ready to run needs a core for it first.</summary>
    public ulong WaitMaxNanos;
    public ulong CpuNanos, ElapsedNanos, MostThreads, Unlisted;
    /// <summary>Of <see cref="CpuNanos"/>, what the watching thread used.</summary>
    public ulong WatcherCpuNanos;
    /// <summary>Threads that the watching thread resumed, because the loop itself was stopped while it held them.</summary>
    public ulong Rescued;
}
