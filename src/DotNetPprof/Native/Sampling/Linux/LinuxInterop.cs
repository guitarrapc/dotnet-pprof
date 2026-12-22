using System.Runtime.InteropServices;

namespace DotNetPprof.Native.Sampling.Linux;

/// <summary>The few libc calls the perf_event sampler needs. LibraryImport only, so NativeAOT can call them.</summary>
internal static unsafe partial class LinuxInterop
{
    private const string Libc = "libc";

    public const int PROT_READ = 0x1;
    public const int PROT_WRITE = 0x2;
    public const int MAP_SHARED = 0x01;

    public const int EPERM = 1;
    public const int ENOENT = 2;
    public const int ESRCH = 3;
    public const int E2BIG = 7;
    public const int ENOMEM = 12;
    public const int EACCES = 13;
    public const int ENODEV = 19;
    public const int EINVAL = 22;
    public const int EMFILE = 24;
    public const int ENOSYS = 38;
    public const int EOPNOTSUPP = 95;

    // syscall() takes varargs. Its integer arguments travel in the same registers as a normal call on
    // x86-64 and arm64 Linux, and glibc and musl only copy the registers, so a fixed signature is safe.
    [LibraryImport(Libc, EntryPoint = "syscall", SetLastError = true)]
    private static partial long Syscall5(long number, void* a1, int a2, int a3, int a4, nuint a5);

    [LibraryImport(Libc, EntryPoint = "syscall", SetLastError = true)]
    private static partial long Syscall0(long number);

    [LibraryImport(Libc, EntryPoint = "mmap", SetLastError = true)]
    public static partial void* Mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);

    [LibraryImport(Libc, EntryPoint = "munmap", SetLastError = true)]
    public static partial int Munmap(void* addr, nuint length);

    [LibraryImport(Libc, EntryPoint = "ioctl", SetLastError = true)]
    public static partial int Ioctl(int fd, nuint request, int argument);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVec
    {
        public void* Base;
        public nuint Length;
    }

    [LibraryImport(Libc, EntryPoint = "process_vm_readv", SetLastError = true)]
    private static partial nint ProcessVmReadv(int pid, IoVec* local, nuint localCount, IoVec* remote, nuint remoteCount, nuint flags);

    /// <summary>Reads memory of this process without faulting: false when the range is not mapped (or not readable).</summary>
    public static bool TryRead(ulong address, Span<byte> destination)
    {
        fixed (byte* p = destination)
        {
            var local = new IoVec { Base = p, Length = (nuint)destination.Length };
            var remote = new IoVec { Base = (void*)address, Length = (nuint)destination.Length };
            return ProcessVmReadv(Environment.ProcessId, &local, 1, &remote, 1, 0) == destination.Length;
        }
    }

    private static int? _readErrno;

    /// <summary>
    /// 0 when <see cref="TryRead"/> works here, else why not (the errno; EPERM where a seccomp profile or a sandbox
    /// refuses process_vm_readv). Probed once: <see cref="TryRead"/> alone cannot tell a refusal from an unmapped page.
    /// </summary>
    public static int ReadMemoryErrno => _readErrno ??= ProbeRead();

    private static int ProbeRead()
    {
        byte[] source = [0x64, 0x6f, 0x74, 0x6e, 0x65, 0x74, 0x70, 0x70];
        var copy = new byte[source.Length];
        fixed (byte* p = source)
        {
            if (TryRead((ulong)p, copy) && copy.AsSpan().SequenceEqual(source)) return 0;
            return Marshal.GetLastPInvokeError() is var errno and not 0 ? errno : -1;
        }
    }

    [LibraryImport(Libc, EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    [LibraryImport(Libc, EntryPoint = "read", SetLastError = true)]
    public static partial nint Read(int fd, void* buffer, nuint count);

    private static long PerfEventOpenNumber => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 298,
        Architecture.Arm64 or Architecture.LoongArch64 or Architecture.RiscV64 => 241,
        Architecture.X86 => 336,
        Architecture.Arm => 364,
        var a => throw new PlatformNotSupportedException($"perf_event_open: unknown syscall number on {a}"),
    };

    private static long GettidNumber => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 186,
        Architecture.Arm64 or Architecture.LoongArch64 or Architecture.RiscV64 => 178,
        Architecture.X86 => 224,
        Architecture.Arm => 224,
        var a => throw new PlatformNotSupportedException($"gettid: unknown syscall number on {a}"),
    };

    /// <summary>perf_event_open(attr, pid, cpu, group_fd, flags). Returns the fd, or -1 with the errno.</summary>
    public static int PerfEventOpen(void* attr, int tid, int cpu, int groupFd, nuint flags, out int errno)
    {
        var fd = Syscall5(PerfEventOpenNumber, attr, tid, cpu, groupFd, flags);
        errno = fd < 0 ? Marshal.GetLastSystemError() : 0;
        return (int)fd;
    }

    public static int GetTid() => (int)Syscall0(GettidNumber);

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int Fd;
        public short Events;
        public short ReturnedEvents;
    }

    public const short POLLIN = 0x1;

    [LibraryImport(Libc, EntryPoint = "poll", SetLastError = true)]
    public static partial int Poll(PollFd* fds, nuint count, int timeoutMilliseconds);

    [StructLayout(LayoutKind.Sequential)]
    private struct RUsage
    {
        public long UserSeconds, UserMicroseconds, SystemSeconds, SystemMicroseconds;
        public fixed long Rest[14];
    }

    [LibraryImport(Libc, EntryPoint = "getrusage", SetLastError = true)]
    private static partial int GetRUsage(int who, RUsage* usage);

    /// <summary>The CPU time spent in the kernel, in nanoseconds: of the whole process, or of the calling thread.</summary>
    public static long SystemTimeNanos(bool thread)
    {
        RUsage usage;
        if (GetRUsage(thread ? 1 : 0, &usage) != 0) return 0; // RUSAGE_THREAD 1, RUSAGE_SELF 0
        return usage.SystemSeconds * 1_000_000_000 + usage.SystemMicroseconds * 1_000;
    }

    private const int RLIMIT_NOFILE = 7; // the same on x86-64 and arm64 (asm-generic)

    [StructLayout(LayoutKind.Sequential)]
    private struct RLimit
    {
        public ulong Current;
        public ulong Max;
    }

    [LibraryImport(Libc, EntryPoint = "getrlimit", SetLastError = true)]
    private static partial int GetRLimit(int resource, RLimit* limit);

    /// <summary>The soft limit of open file descriptors (ulimit -n), or null when it cannot be read or is unlimited.</summary>
    public static long? OpenFileLimit()
    {
        RLimit limit;
        if (GetRLimit(RLIMIT_NOFILE, &limit) != 0 || limit.Current > long.MaxValue) return null;
        return (long)limit.Current;
    }
}
