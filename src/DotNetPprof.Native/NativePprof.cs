using System.Diagnostics;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Native;

/// <summary>Options of a native CPU profile.</summary>
public sealed class NativePprofOptions
{
    /// <summary>The pprof file to write.</summary>
    public required string Cpu { get; init; }

    /// <summary>
    /// CPU time of a thread between two of its samples. Default 1 ms (1000 samples per second of CPU).
    /// Shorter gives more detail at more cost; the kernel slows down a too fast rate on its own
    /// (kernel.perf_event_max_sample_rate), which the profile header reports as throttled.
    /// </summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMilliseconds(1);

    /// <summary>Ring buffer pages per thread (a power of two). Default 64 (256 KB with 4 KB pages).</summary>
    public int BufferPages { get; init; } = 64;
}

/// <summary>
/// CPU profiles sampled by the operating system instead of the .NET runtime. Works with NativeAOT,
/// and sees all the code a thread runs: AOT-compiled methods, code generated at run time (memfd,
/// anonymous memory), native libraries. Linux only for now (perf_event_open, user space).
/// <code>
/// using var _ = NativePprof.StartCpuProfile("cpu.pb.gz");
/// </code>
/// Open the file with <c>go tool pprof -http=: cpu.pb.gz</c>. Every frame keeps its address:
/// <c>go tool pprof -granularity=addresses</c> shows the time per instruction.
/// Call stacks are walked along frame pointers, so code without them (some native libraries, a code
/// generator that does not push rbp / x29) loses its callers.
/// </summary>
public static class NativePprof
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static NativePprofSession? _current;

    /// <summary>True when this OS has a native sampler (Linux today).</summary>
    public static bool IsSupported => OperatingSystem.IsLinux();

    public static NativePprofSession StartCpuProfile(string path) => Start(new NativePprofOptions { Cpu = path });

    /// <summary>
    /// Starts sampling every thread of this process.
    /// Throws <see cref="NativeProfilerUnavailableException"/> with the reason and the fix when the OS refuses
    /// (perf_event_paranoid, container seccomp), and <see cref="PlatformNotSupportedException"/> off Linux.
    /// </summary>
    public static NativePprofSession Start(NativePprofOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Interval < TimeSpan.FromMicroseconds(10))
            throw new ArgumentOutOfRangeException(nameof(options), options.Interval, "Interval must be at least 10 microseconds.");
        if (!IsSupported)
            throw new PlatformNotSupportedException("Native CPU profiles need Linux today (perf_event_open). Windows and macOS are planned.");
        if (!Gate.Wait(0))
            throw new InvalidOperationException("A native CPU profile is already being recorded in this process.");

        try
        {
            var symbolizer = new LinuxSymbolizer();
            var source = new PerfEventSource((long)options.Interval.TotalNanoseconds, options.BufferPages, symbolizer.Snapshot);
            var start = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();
            source.Start();
            var session = new NativePprofSession(options.Cpu, source, symbolizer, start, sw);
            _current = session;
            return session;
        }
        catch
        {
            Gate.Release();
            throw;
        }
    }

    /// <summary>Stops the running native profile and writes its file. No-op when none runs.</summary>
    public static void Stop() => _current?.Stop();

    internal static void Release(NativePprofSession session)
    {
        if (Interlocked.CompareExchange(ref _current, null, session) == session) Gate.Release();
    }
}

/// <summary>A running native CPU profile. Dispose (or Stop) writes the file.</summary>
public sealed class NativePprofSession : IDisposable
{
    private readonly ISampleSource _source;
    private readonly ISymbolizer _symbolizer;
    private readonly DateTimeOffset _start;
    private readonly Stopwatch _sw;
    private readonly EventHandler _onProcessExit;
    private readonly Lock _lock = new();
    private bool _stopped;

    internal NativePprofSession(string path, ISampleSource source, ISymbolizer symbolizer, DateTimeOffset start, Stopwatch sw)
    {
        Path = path;
        _source = source;
        _symbolizer = symbolizer;
        _start = start;
        _sw = sw;
        // Like PprofSession: an Environment.Exit still writes the file, and never changes the exit code.
        _onProcessExit = (_, _) =>
        {
            try { Stop(); }
            catch (Exception e)
            {
                try { Console.Error.WriteLine($"dotnet-pprof: could not write the native profile at process exit: {e.Message}"); }
                catch { /* stderr may be gone too */ }
            }
        };
        AppDomain.CurrentDomain.ProcessExit += _onProcessExit;
    }

    /// <summary>The file this session writes.</summary>
    public string Path { get; }

    public void Stop()
    {
        lock (_lock)
        {
            if (_stopped) return;
            _stopped = true;
        }
        AppDomain.CurrentDomain.ProcessExit -= _onProcessExit;
        try
        {
            var samples = _source.Stop();
            var duration = _sw.Elapsed;
            var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var buffer = new MemoryStream();
            var comments = new List<string>
            {
                "dotnet-pprof native: perf_event task-clock, user space, call stacks by frame pointers",
            };
            NativeProfileWriter.Write(buffer, samples, _symbolizer, _start, duration, comments.Concat(Header(samples)));
            File.WriteAllBytes(Path, buffer.ToArray());
        }
        finally
        {
            _source.Dispose();
            NativePprof.Release(this);
        }
    }

    private IEnumerable<string> Header(SampleSet samples)
    {
        yield return $"dotnet-pprof native: samples={samples.Samples} lost={samples.Lost} throttled={samples.Throttled} stacks={samples.Stacks.Count()}";
        foreach (var note in _symbolizer.Notes) yield return "dotnet-pprof native: " + note;
        foreach (var note in samples.Notes.Distinct().Take(10)) yield return "dotnet-pprof native: " + note;
    }

    public void Dispose() => Stop();
}

/// <summary>The OS does not allow sampling this process. The message says why and how to allow it.</summary>
public sealed class NativeProfilerUnavailableException(string message) : Exception(message);
