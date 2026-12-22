using System.Diagnostics.Tracing;
using BenchmarkDotNet.Attributes;
using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Symbols;
using DotNetPprof.Proto;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotNetPprof.Benchmarks;

// The work the profiler does while the app runs: every sample (1000 per second and thread) and every
// 100 ms scan. Allocation here is what a long recording costs the app's GC.
[MemoryDiagnoser]
public class WhileRecording
{
    private ulong[][] _stacks = [];
    private LinuxSymbolizer _symbolizer = null!;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        // 200 distinct stacks of 24 frames, as a busy app has a few hundred.
        _stacks = Enumerable.Range(0, 200)
            .Select(_ => Enumerable.Range(0, 24).Select(_ => 0x7f00_0000_0000UL + (ulong)random.Next(0, 1 << 24)).ToArray())
            .ToArray();
        _symbolizer = new LinuxSymbolizer();
        _symbolizer.Snapshot();
    }

    /// <summary>1000 samples into a SampleSet: one second of one busy thread.</summary>
    [Benchmark]
    public long SampleSetAdd1000()
    {
        var set = new SampleSet { PeriodNanos = 1_000_000 };
        for (var i = 0; i < 1000; i++) set.Add(i & 3, _stacks[i % _stacks.Length]);
        return set.Samples;
    }

    /// <summary>The scan of /proc/self/maps the reader runs every 100 ms (nothing new mapped).</summary>
    [Benchmark]
    public void MapsSnapshot() => _symbolizer.Snapshot();
}

// The work at the end of a recording: converting what was sampled and writing the file.
[MemoryDiagnoser]
public class AtStop
{
    private SampleSet _samples = null!;
    private byte[] _nettrace = [];
    private byte[] _jitDump = [];
    private ProfileBuilder _profile = null!;
    private string? _jitDumpPath;

    [GlobalSetup]
    public void Setup()
    {
        // Real samples of this process: one second of a few busy threads.
        ClrCodeMap.Acquire();
        _jitDumpPath = ClrCodeMap.JitDumpPath;
        var source = new PerfEventSource(1_000_000, 32, null);
        source.Start();
        Busy(TimeSpan.FromSeconds(1));
        _samples = source.Stop();
        source.Dispose();
        _jitDump = File.Exists(_jitDumpPath) ? File.ReadAllBytes(_jitDumpPath) : [];

        // A SampleProfiler trace of this process (what the NativeAOT wall profile reads).
        using var session = new DiagnosticsClient(Environment.ProcessId).StartEventPipeSession(
            [new EventPipeProvider("Microsoft-DotNETCore-SampleProfiler", EventLevel.Informational)], requestRundown: false);
        var copy = Task.Run(async () =>
        {
            using var ms = new MemoryStream();
            await session.EventStream.CopyToAsync(ms);
            return ms.ToArray();
        });
        Busy(TimeSpan.FromSeconds(1));
        session.Stop();
        _nettrace = copy.Result;

        _profile = Convert();
        Console.WriteLine($"// samples={_samples.Samples} stacks={_samples.Stacks.Count()} nettrace={_nettrace.Length / 1024}KB jitdump={_jitDump.Length / 1024}KB profile={_profile.ToGzipBytes().Length / 1024}KB");
    }

    [GlobalCleanup]
    public void Cleanup() => ClrCodeMap.Release();

    private static void Busy(TimeSpan time)
    {
        var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            var end = DateTime.UtcNow + time;
            ulong x = 1;
            while (DateTime.UtcNow < end) x = Work.Step(x);
            GC.KeepAlive(x);
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
    }

    private ProfileBuilder Convert()
    {
        var symbolizer = new LinuxSymbolizer(jitDumpPath: _jitDumpPath);
        symbolizer.Snapshot();
        return NativeProfileConverter.Convert(_samples, symbolizer);
    }

    /// <summary>Raw addresses to a profile: symbols (ELF, jitdump), stack repair, pprof tables.</summary>
    [Benchmark]
    public ProfileBuilder NativeConvert() => Convert();

    /// <summary>The pprof encoding and gzip of the converted profile.</summary>
    [Benchmark]
    public void WriteGzip() => _profile.WriteGzip(Stream.Null);

    [Benchmark]
    public long NettraceRead()
    {
        long n = 0;
        new NettraceReader().Read(new MemoryStream(_nettrace), (in TraceEventRecord e) => n += e.Stack.Length);
        return n;
    }

    [Benchmark]
    public int JitDumpParse() => JitDump.Parse(_jitDump).Count;

    /// <summary>The symbols of the runtime library (dynsym), as at the first address in it.</summary>
    [Benchmark]
    public int ElfReadCoreclr() =>
        ElfFile.TryRead(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "libcoreclr.so"))?.Symbols.Count ?? 0;

    /// <summary>The full symbol table of a NativeAOT app (its .dbg file, given by DOTNET_PPROF_BENCH_ELF), as at stop under AOT.</summary>
    [Benchmark]
    public int ElfReadAotSymbols() =>
        Environment.GetEnvironmentVariable("DOTNET_PPROF_BENCH_ELF") is { } path ? ElfFile.TryRead(path)?.Symbols.Count ?? 0 : 0;
}

internal static class Work
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static ulong Step(ulong x)
    {
        for (var i = 0; i < 1000; i++) x = (x ^ (ulong)i) * 1099511628211UL;
        return x;
    }
}
