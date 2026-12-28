using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Validators;
using DotNetPprof.BenchmarkDotNet;
using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Symbols;
using DotNetPprof.Proto;
using Perftools.Profiles;
using static DotNetPprof.Native.Sampling.Linux.PerfEventSource;

namespace DotNetPprof.Tests;

/// <summary>Every profile a recording says it wrote is there, as the kind it is.</summary>
[Collection(nameof(LifecycleState))]
public sealed class OutputInvariantTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-out-").FullName;

    public void Dispose()
    {
        ProfileFile.WriteHook = null;
        EventPipeRecording.ConvertHook = null;
        // The links first: a recursive delete must not go through them.
        foreach (var link in Directory.EnumerateDirectories(_dir).Where(d => new DirectoryInfo(d).LinkTarget is not null)) Directory.Delete(link);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string At(params string[] parts) => Path.Combine([_dir, .. parts]);

    /// <summary>A symbolic link, on Windows a junction (which needs no privilege).</summary>
    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, Path.GetFullPath(target, Path.GetDirectoryName(link)!)]) { RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private static string ValueType(string path)
    {
        var p = KnownWorkloadTests.Read(path);
        return p.StringTable[(int)p.SampleType[^1].Type];
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)] // the directory comes only with the first profile
    [InlineData(true, true)]
    public void OneFileByTwoPathsIsRefusedAtTheStart(bool exists, bool chain)
    {
        if (exists || OperatingSystem.IsWindows()) Directory.CreateDirectory(At("real", "sub"));
        Link(At("alias"), "real");
        if (chain) Link(At("second"), At("alias", "sub"));
        var other = chain ? At("second", "p.gz") : At("alias", "sub", "p.gz");
        var e = Assert.Throws<ArgumentException>(() => Pprof.Start(new() { Allocs = At("real", "sub", "p.gz"), Mutex = other }));
        Assert.Contains("allocs and mutex", e.Message);
        Assert.Contains(other, e.Message);
        // Nothing runs, and other names in the one directory are fine.
        var result = Pprof.Start(new() { Allocs = At("real", "sub", "a.gz"), Mutex = At("alias", "sub", "m.gz") }).Stop();
        Assert.True(result.Succeeded);
        Assert.Equal("alloc_space", ValueType(At("real", "sub", "a.gz")));
        Assert.Equal("delay", ValueType(At("real", "sub", "m.gz")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the second profile fails: the cleanup of its path must not take the first one
    public void DirectoryLinkedWhileRecordingLosesNoProfileSilently(bool conversionFails)
    {
        Directory.CreateDirectory(At("real"));
        if (conversionFails)
            EventPipeRecording.ConvertHook = (kind, log, lines, window) => kind == ProfileKind.Mutex
                ? throw new InvalidOperationException("mutex conversion failed (test)") : ProfileConverter.Convert(kind, log, lines, window);
        var session = Pprof.Start(new() { Allocs = At("real", "p.gz"), Mutex = At("alias", "p.gz") });
        Link(At("alias"), "real");
        var result = session.Stop();
        Assert.False(result.Succeeded);
        var allocs = result.Outputs.Single(o => o.Kind == ProfileKind.Allocs);
        var mutex = result.Outputs.Single(o => o.Kind == ProfileKind.Mutex);
        Assert.True(allocs.Written);
        Assert.Equal("alloc_space", ValueType(allocs.Path));
        Assert.Contains(conversionFails ? "conversion failed" : "are the same file", mutex.Error!.Message);
        Assert.Equal(["p.gz"], Directory.EnumerateFiles(At("real")).Select(Path.GetFileName)); // no temporary file left
    }

    [Fact]
    public void ProfileOfThisRecordingIsNotDeletedAsAnOlderOne()
    {
        // One file by two paths that only the file system knows (here a hard link, as a mount), and no way to ask it.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "makes a hard link with ln");
        using var stale = File.Create(At("old"));
        ProfileFile.WriteHook = path =>
        {
            if (!path.EndsWith("mutex", StringComparison.Ordinal)) return;
            using var ln = Process.Start("ln", ["-f", At("allocs"), At("mutex")]);
            ln.WaitForExit();
            throw new IOException("no space for a temporary file (test)");
        };
        var result = Pprof.Start(new() { Allocs = At("allocs"), Mutex = At("mutex") }).Stop();
        Assert.Contains("(test)", result.Outputs.Single(o => o.Kind == ProfileKind.Mutex).Error!.Message);
        Assert.True(File.Exists(At("mutex")));
        // An older file still goes.
        ProfileFile.WriteHook = path => { if (path == At("old")) throw new IOException("(test)"); };
        Assert.False(Pprof.Start(new() { Allocs = At("allocs"), Mutex = At("old") }).Stop().Succeeded);
        Assert.False(File.Exists(At("old")));
    }

    [Fact]
    public void DeviceIsWrittenToAndNotReplaced()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "/dev/fd");
        using var file = File.Open(At("file"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
        var device = $"/dev/fd/{file.SafeFileHandle.DangerousGetHandle()}";
        var output = Assert.Single(Pprof.Start(new() { Allocs = device }).Stop().Outputs);
        Assert.Null(output.Error);
        Assert.Equal("alloc_space", ValueType(At("file")));
        // Nor deleted, when there is no profile.
        Assert.Null(ProfileFile.DeleteStale(device));
        Assert.True(File.Exists(device));
    }

    private sealed class FullDisk(int room) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Length + count > room) throw new IOException("No space left on device (test)");
            base.Write(buffer, offset, count);
        }
    }

    [Fact]
    public async Task TraceThatCannotBeSavedIsReadToItsEnd()
    {
        // The runtime ends a session only when all its events are read.
        var events = new MemoryStream(new byte[1 << 20]);
        var copy = new TraceCopy(events, new FullDisk(200_000));
        var e = await Assert.ThrowsAsync<IOException>(() => copy.Completion);
        Assert.Contains("No space left", e.Message);
        Assert.Same(e, copy.WriteError);
        Assert.Equal(events.Length, events.Position);

        var whole = new MemoryStream();
        await new TraceCopy(new MemoryStream([1, 2, 3]), whole).Completion;
        Assert.Equal([1, 2, 3], whole.ToArray());
    }

    [Fact]
    public void EventReaderNeedsNoThreadPoolAndIsInNoProfile()
    {
        // The runtime's sampler sees every managed thread, on every OS: the reader too, unless it is left out by its id.
        var all = "";
        var withoutOwn = "";
        EventPipeRecording.ConvertHook = (kind, log, lines, window) =>
        {
            all = Text(ProfileConverter.Convert(kind, log, lines, window));
            withoutOwn = Text(ProfileConverter.Convert(kind, log, lines, window, ProfilerThreads.Ids));
            return new ProfileBuilder();
        };
        // A reader that waits for the whole recording, as one of a quiet app does.
        using var events = new BlockedStream();
        using var other = new TraceCopy(events, Stream.Null);
        Assert.False(events.OnThreadPool);
        var recording = EventPipeRecording.Start([ProfileKind.Wall], Environment.ProcessId);
        var start = Stopwatch.GetTimestamp();
        Thread.Sleep(300);
        recording.Stop(new RecordingWindow(DateTimeOffset.UtcNow, start, Stopwatch.GetTimestamp()));
        Assert.Contains(nameof(BlockedStream), all);
        Assert.DoesNotContain(nameof(BlockedStream), withoutOwn);
        Assert.Contains(nameof(EventReaderNeedsNoThreadPoolAndIsInNoProfile), withoutOwn);

        // The recording's own conversion leaves its reader out by itself.
        EventPipeRecording.ConvertHook = null;
        recording = EventPipeRecording.Start([ProfileKind.Wall], Environment.ProcessId);
        start = Stopwatch.GetTimestamp();
        Thread.Sleep(300);
        var (profiles, _) = recording.Stop(new RecordingWindow(DateTimeOffset.UtcNow, start, Stopwatch.GetTimestamp()));
        var own = Text(profiles[ProfileKind.Wall]);
        Assert.Contains(nameof(EventReaderNeedsNoThreadPoolAndIsInNoProfile), own);
        Assert.DoesNotContain(nameof(TraceCopy), own);

        static string Text(ProfileBuilder b)
        {
            using var gz = new GZipStream(new MemoryStream(b.ToGzipBytes()), CompressionMode.Decompress);
            return string.Join('\n', Profile.Parser.ParseFrom(gz).StringTable);
        }
    }

    /// <summary>A session that sends nothing until it is disposed.</summary>
    private sealed class BlockedStream : MemoryStream
    {
        private readonly ManualResetEventSlim _reading = new(), _end = new();
        private bool _onThreadPool;

        public bool OnThreadPool
        {
            get
            {
                Assert.True(_reading.Wait(TimeSpan.FromSeconds(30)));
                return _onThreadPool;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _onThreadPool = Thread.CurrentThread.IsThreadPoolThread;
            _reading.Set();
            _end.Wait();
            return 0;
        }

        protected override void Dispose(bool disposing) => _end.Set();
    }

    [Fact]
    public void ResolvesLinksAsTheOsDoes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "symbolic links need a privilege");
        Directory.CreateDirectory(At("a", "b"));
        Directory.CreateSymbolicLink(At("link"), Path.Combine("a", "b"));
        Directory.CreateSymbolicLink(At("a", "b", "up"), ".."); // relative to where it is, not to the path that leads to it
        Directory.CreateSymbolicLink(At("loop"), "loop");
        var root = OutputPath.Resolve(At("x"))[..^2]; // the temp directory can be a link itself (macOS)
        Assert.Equal(Path.Combine(root, "a", "p"), OutputPath.Resolve(At("link", "up", "p")));
        Assert.Equal(Path.Combine(root, "a", "b", "new", "p"), OutputPath.Resolve(At("link", "new", "p")));
        Assert.Equal(At("loop", "p"), OutputPath.Resolve(At("loop", "p")));
    }

    public sealed class Named(string content)
    {
        public string Content => content;
        public override string ToString() => "same text";
    }

    public class LongParameters
    {
        public static IEnumerable<string> Texts => [new string('x', 30) + "A" + new string('x', 30), new string('x', 30) + "B" + new string('x', 30)];
        [ParamsSource(nameof(Texts))] public string? Text;
        [Benchmark] public int Length() => Text!.Length;
    }

    public class ObjectParameters
    {
        public static IEnumerable<int[]> Arrays => [[1, 2], [1, 3]];
        public static IEnumerable<Named> Objects => [new("a"), new("b")];
        [Benchmark, ArgumentsSource(nameof(Arrays))] public int Sum(int[] a) => a.Length;
        [Benchmark, ArgumentsSource(nameof(Objects))] public int Read(Named o) => o.Content.Length;
    }

    [Theory]
    [InlineData(typeof(LongParameters), 2)]
    [InlineData(typeof(ObjectParameters), 4)]
    public void EveryBenchmarkHasAFileOfItsOwn(Type type, int count)
    {
        string[] Names()
        {
            // BenchmarkDotNet makes the cases anew for each run.
            var run = BenchmarkConverter.TypeToBenchmarks(type, ManualConfig.CreateEmpty());
            var diagnoser = new PprofDiagnoser([ProfileKind.Allocs]);
            Assert.Empty(diagnoser.Validate(new ValidationParameters(run.BenchmarksCases, run.Config)));
            return [.. run.BenchmarksCases.Select(diagnoser.FileName)];
        }
        var names = Names();
        Assert.Equal(count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(names, n => Assert.Matches("-[0-9a-f]{8}$", n));
        Assert.Equal(names, Names()); // for -diff_base
    }

    public sealed class Throwing : IFormattable
    {
        public string ToString(string? format, IFormatProvider? provider) => throw new InvalidOperationException("no text (test)");
        public override string ToString() => "throwing";
    }

    public class ThrowingParameters
    {
        public static IEnumerable<Throwing> Values => [new(), new()];
        [Benchmark, ArgumentsSource(nameof(Values))] public int Read(Throwing t) => t.GetHashCode();
    }

    public static class First
    {
        public class Same { [Benchmark] public int Run() => 1; }
    }

    public static class Second
    {
        public class Same { [Benchmark] public int Run() => 2; }
        public class Alone { [Benchmark] public int Run() => 3; }
    }

    public class Generic<T> { [Benchmark] public int Run() => 4; }

    // As in a process of its own (a filter): no other benchmark ran.
    private static string[] AloneNames(Type type)
    {
        var run = BenchmarkConverter.TypeToBenchmarks(type, ManualConfig.CreateEmpty());
        return BenchmarkFileNames.Assign([.. run.BenchmarksCases.Select(PprofDiagnoser.NameCase)], []);
    }

    [Fact]
    public void ParameterWithoutTextDoesNotEndTheRun() => Assert.Equal(2, AloneNames(typeof(ThrowingParameters)).Distinct().Count());

    [Fact]
    public void NamesDoNotDependOnWhatElseRuns()
    {
        Assert.Equal(["Alone.Run"], AloneNames(typeof(Second.Alone)));
        // Written out: another name would lose the files of the runs before it (-diff_base).
        Assert.Equal(["Same.Run-d9519e66"], AloneNames(typeof(First.Same)));
        Assert.Equal(["Same.Run-61afc6d2"], AloneNames(typeof(Second.Same)));
        Assert.NotEqual(AloneNames(typeof(Generic<int>)), AloneNames(typeof(Generic<string>)));
    }

    [Theory]
    [InlineData("x", 1)]
    [InlineData("\u3042", 3)]
    [InlineData("\U0001F600", 4)]
    [InlineData("\ud800", 3)] // half a character
    public void LongNameStaysAFileName(string character, int size)
    {
        string Name(string end) => BenchmarkFileNames.Assign([new("B.Run-" + string.Concat(Enumerable.Repeat(character, 300)) + end, "Job", end)], [])[0];
        Assert.NotEqual(Name("a"), Name("b"));
        Assert.Equal(Name("a"), Name("a"));
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(Name("a")), 209 - size, 209);
        var path = At(Name("a") + ".allocs.pb.gz");
        var (error, _) = ProfileFile.Write(new ProfileBuilder().AddSampleType("samples", "count"), path);
        Assert.Null(error);
    }

    [Fact]
    public void NamesStayApartWhateverTheIdentitiesAre()
    {
        BenchmarkFileNames.Case Case(string identity, string name = "B.Run", bool ambiguous = false) => new(name, "Job", identity, ambiguous);
        // The same identity twice, and a benchmark whose own name is the hashed name of another.
        var hashed = BenchmarkFileNames.Assign([Case("x"), Case("y")], [])[0];
        BenchmarkFileNames.Case[] cases = [Case("other", hashed), Case("x"), Case("x"), Case("y")];
        var names = BenchmarkFileNames.Assign(cases, []);
        Assert.Equal(4, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(names, BenchmarkFileNames.Assign(cases, []));
        // Ambiguous names, each alone in its process (a filter), in one artifacts folder.
        Assert.NotEqual(BenchmarkFileNames.Assign([Case("x", ambiguous: true)], []), BenchmarkFileNames.Assign([Case("y", ambiguous: true)], []));
        // The two forms of one accented letter are one name on macOS.
        Assert.NotEqual(names[0], BenchmarkFileNames.Assign([Case("1", "B.\u00e9"), Case("2", "B.e\u0301")], [])[1]);
        Assert.All(BenchmarkFileNames.Assign([Case("1", "B.\u00e9"), Case("2", "B.e\u0301")], []), n => Assert.Matches("-[0-9a-f]{8}$", n));
    }
}

/// <summary>What happens outside the recording changes neither the values nor what the profile says about its quality.</summary>
[Collection(nameof(LifecycleState))]
public sealed class WindowInvariantTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-window-").FullName;

    public void Dispose()
    {
        EventPipeRecording.ConvertHook = null;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Deep(int depth, Action leaf)
    {
        if (depth == 0) leaf();
        else Deep(depth - 1, leaf);
        GC.KeepAlive(leaf); // no tail call
    }

    [Fact]
    public void EventsOutsideTheRecordingLeaveNoTraceInAnyProfile()
    {
        // Real events (deep stacks, a contention), converted once as recorded and once as if all came after the end.
        var outside = new Dictionary<ProfileKind, ProfileBuilder>();
        EventPipeRecording.ConvertHook = (kind, log, lines, window) =>
        {
            outside[kind] = ProfileConverter.Convert(kind, log, lines, window with { Start = window.Start - 1, Stop = window.Start - 1 });
            return ProfileConverter.Convert(kind, log, lines, window);
        };
        string At(string name) => Path.Combine(_dir, name + ".pb.gz");
        var session = Pprof.Start(new() { Cpu = At("cpu"), CpuSampler = CpuSampler.Runtime, Allocs = At("allocs"), Mutex = At("mutex") });
        var gate = new object();
        Monitor.Enter(gate);
        var waiter = new Thread(() => Deep(150, () => { lock (gate) { } }));
        waiter.Start();
        Deep(150, () =>
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 200) GC.KeepAlive(new byte[10_000]);
        });
        Monitor.Exit(gate);
        waiter.Join();
        var result = session.Stop();
        Assert.All(result.Outputs, o =>
        {
            Assert.True(o.Quality!.Samples > 0);
            Assert.Contains(o.Quality.Issues, i => i.Kind == QualityIssueKind.StacksTruncated);
        });
        Assert.Equal(3, outside.Count);
        Assert.All(outside.Values, b =>
        {
            b.Names.AddTo(b, "test", degrades: false);
            Assert.Equal(0, b.Quality!.Samples);
            // Who took the samples is said whatever was recorded; nothing else is, because no event counts.
            Assert.DoesNotContain(b.Quality.Issues, i => i.Kind != QualityIssueKind.RuntimeSampler);
            Assert.Null(b.Quality.UnnamedRatio);
            Assert.Equal(0, b.SampleCount);
        });
    }

    private static (long, long, long, long, long, long) Counts(SampleSet s) =>
        (s.Samples, s.Stacks.Sum(x => x.Value), s.Records, s.Lost, s.Discarded, s.Truncated);

    private static readonly ulong[] Stack = [0x1000, SampleSet.TruncatedFrame];

    private static ((long, long, long, long, long, long) Block, (long, long, long, long, long, long) Wall) Replay(
        params (ulong, SwitchKind, int, ulong[]?)[] records)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        using var source = new PerfEventSource(1_000_000, 64, null, PerfMode.OffCpu, withPreempted: true);
        source.OpenWindow(100);
        source.CloseWindow(200);
        source.TestReplay(records);
        return (Counts(source.Stop()), Counts(source.AllOffCpu!));
    }

    private static (ulong, SwitchKind, int, ulong[]?)[] Wait(int tid, ulong from, ulong to) =>
        [(from, SwitchKind.OutSample, tid, Stack), (from, SwitchKind.Out, tid, null), (to, SwitchKind.In, tid, null)];

    [Fact]
    public void RecordsLostBeforeOrAfterTheRecordingAreNotItsLoss()
    {
        var inside = Wait(1, 110, 120);
        var alone = Replay(inside);
        Assert.Equal((1, 10, 3, 0, 0, 1), alone.Block);
        var before = Wait(2, 50, 80);
        Assert.Equal(alone, Replay([.. before[..2], (60, SwitchKind.Lost, 0, null), before[2], .. inside]));
        // Seen running again, unseen how: the wait ended before the loss.
        Assert.Equal(alone, Replay([.. before[..2], (60, SwitchKind.Lost, 0, null), .. Wait(2, 70, 90), .. inside]));
        // After the end, with a record after it before the loss.
        Assert.Equal(alone, Replay([.. inside, .. Wait(3, 210, 220), .. Wait(3, 230, 240)[..2], (250, SwitchKind.Lost, 0, null)]));
        // A wait across the end is whole: the thread was off the CPU until then.
        Assert.Equal((2, 20, 5, 0, 0, 2), Replay([.. inside, .. Wait(4, 190, 0)[..2], .. Wait(3, 210, 220), (250, SwitchKind.Lost, 0, null)]).Block);
    }

    [Fact]
    public void LossThatReachesTheRecordingCounts()
    {
        var inside = Wait(1, 110, 120);
        // Off the CPU at a loss before the start, and still at the start: its wait inside is left out, and says so.
        Assert.Equal((1, 10, 4, 0, 1, 1), Replay([.. Wait(2, 50, 0)[..2], (60, SwitchKind.Lost, 0, null), .. inside, (150, SwitchKind.In, 2, null)]).Block);
        // Inside.
        Assert.Equal((1, 10, 5, 1, 1, 1), Replay([.. inside, .. Wait(2, 130, 0)[..2], (140, SwitchKind.Lost, 0, null)]).Block);
        // Between a record inside and one after the end: can be inside.
        Assert.Equal((1, 10, 5, 1, 1, 1), Replay([.. inside, .. Wait(2, 190, 0)[..2], (205, SwitchKind.Lost, 0, null)]).Block);
    }

    [Fact]
    public void HeapSaysWhenTheFullGcAtTheEndIsMissing()
    {
        RecordingQuality? late = null;
        EventPipeRecording.ConvertHook = (kind, log, lines, window) =>
        {
            // With a later end the samples after the GC are of the recording, as if its own GC had been cut off.
            late = ProfileConverter.Convert(kind, log, lines, window with { Stop = long.MaxValue - 1 }).Quality;
            return ProfileConverter.Convert(kind, log, lines, window);
        };
        // 50 MB at a sample per 100 KB on average. Not another thread that allocates all the time: on a busy machine it may
        // not run between the GC and the end of the session.
        static void Allocate() { for (var i = 0; i < 1000; i++) GC.KeepAlive(new byte[50_000]); }
        EventPipeRecording.AfterFullGcHook = Allocate;
        PprofOutput output;
        try
        {
            var session = Pprof.Start(new() { Heap = Path.Combine(_dir, "heap.pb.gz") });
            Allocate();
            output = Assert.Single(session.Stop().Outputs);
        }
        finally { EventPipeRecording.AfterFullGcHook = null; }
        Assert.DoesNotContain(output.Quality!.Issues, i => i.Kind == QualityIssueKind.NoFullGc);
        Assert.True(Assert.Single(late!.Issues, i => i.Kind == QualityIssueKind.NoFullGc).Degrades);
    }
}

/// <summary>Process-wide state (the registered code, the managed heap): one test at a time, apart from the others.</summary>
[Collection(nameof(NativeCodeState))]
public sealed unsafe class SharedStateInvariantTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-shared-").FullName;

    public void Dispose()
    {
        NativeCode.Clear();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void MemoryOfLockWaitsDoesNotGrowWithTheirNumber()
    {
        var b = new ProfileBuilder().WithQuality(ProfileSource.Runtime).AddSampleType("contentions", "count").AddSampleType("delay", "nanoseconds");
        var ids = Enumerable.Range(0, 32).Select(i => b.Location("F" + i)).ToArray();
        var waits = new LockWaits<int>(RecordingWindow.All, b, _ => (ulong[])ids.Clone(), stack => stack == 1);
        long time = 0;
        void Add(int count)
        {
            for (var i = 0; i < count; i++)
            {
                waits.Start(i % 8, time++, 0);
                if (i % 10 != 0) waits.Stop(i % 8, time++); // the others: end not known
            }
        }
        Add(1_000);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        Add(200_000);
        var grown = GC.GetTotalMemory(forceFullCollection: true) - before;
        Assert.True(grown < 1 << 20, $"200,000 more waits keep {grown / 1024} KB"); // all kept: about 60 MB
        waits.Finish();
        Assert.Equal(201_000, b.Quality!.Samples);
        Assert.Equal(2, b.SampleCount);
    }

    private const int Page = 4096;

    /// <summary>Executable memory of <paramref name="pages"/> pages, each filled with its own byte.</summary>
    private static ulong Executable(int pages)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads memory with process_vm_readv (Linux)");
        Assert.SkipWhen(LinuxInterop.ReadMemoryErrno != 0, "process_vm_readv is refused here");
        const int PROT_EXEC = 4, MAP_PRIVATE = 2, MAP_ANONYMOUS = 0x20;
        var memory = (byte*)LinuxInterop.Mmap(null, (nuint)(pages * Page), LinuxInterop.PROT_READ | LinuxInterop.PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        Assert.SkipWhen(memory == (byte*)-1, "writable and executable memory is refused here");
        for (var i = 0; i < pages; i++) new Span<byte>(memory + i * Page, Page).Fill((byte)(0x50 + i));
        return (ulong)memory;
    }

    private Profile Convert(string valueType, params (ulong Address, int Epoch)[] samples)
    {
        var symbols = new LinuxSymbolizer(perfMapPath: "/nonexistent/perf.map") { CodeDirectory = _dir };
        symbols.Snapshot();
        var set = new SampleSet { PeriodNanos = 1_000_000, Records = samples.Length };
        foreach (var (address, epoch) in samples) set.Add(1, [address], 1_000_000, epoch);
        using var gz = new GZipStream(new MemoryStream(NativeProfileConverter.Convert(set, symbols, valueType).ToGzipBytes()), CompressionMode.Decompress);
        return Profile.Parser.ParseFrom(gz);
    }

    /// <summary>What a profile gives for -disasm: the function each location has in the ELF file of its mapping, and its first byte there.</summary>
    private static List<(string Function, string? InFile, byte? Code)> Disassembled(Profile p) => [.. p.Location.Select(l =>
    {
        var function = p.StringTable[(int)p.Function.Single(f => f.Id == l.Line[0].FunctionId).Name];
        var mapping = p.Mapping.Single(m => m.Id == l.MappingId);
        var file = p.StringTable[(int)mapping.Filename];
        if (!file.EndsWith(".elf", StringComparison.Ordinal)) return (function, (string?)null, (byte?)null);
        var elf = ElfFile.TryRead(file)!;
        return elf.Symbols.TryFind(l.Address, out var name, out _) ? (function, name, elf.ReadSection(".text")[(int)(l.Address - mapping.MemoryStart)]) : (function, "none", null);
    }).OrderBy(x => x.function)];

    [Fact]
    public void SavingOneProfileDoesNotChangeTheCodeOfAnother()
    {
        var code = Executable(2);
        NativeCode.Clear();
        NativeCode.Register((nint)code, 64, "f1");
        NativeCode.Register((nint)(code + Page), 64, "f2");
        var cpu = Convert("cpu", (code, NativeCode.LatestEpoch), (code + Page, NativeCode.LatestEpoch));
        List<(string, string?, byte?)> both = [("f1", "f1", 0x50), ("f2", "f2", 0x51)];
        Assert.Equal(both, Disassembled(cpu));

        // Another profile of the recording that sampled one of them, and one of a later recording that found other code there.
        Assert.Equal([("f1", "f1", (byte?)0x50)], Disassembled(Convert("delay", (code, NativeCode.LatestEpoch))));
        new Span<byte>((void*)code, Page).Fill(0x77);
        Assert.Equal([("f1", "f1", (byte?)0x77), ("f2", "f2", (byte?)0x51)], Disassembled(Convert("cpu", (code, NativeCode.LatestEpoch), (code + Page, NativeCode.LatestEpoch))));
        Assert.Equal(both, Disassembled(cpu));
        Assert.DoesNotContain(Directory.EnumerateFiles(_dir), f => f.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public void CodeThatCannotBeSavedCostsNoProfile()
    {
        var code = Executable(1);
        NativeCode.Clear();
        NativeCode.Register((nint)code, 64, "f1");
        var file = Path.Combine(_dir, "file");
        File.WriteAllText(file, "");
        var symbols = new LinuxSymbolizer(perfMapPath: "/nonexistent/perf.map") { CodeDirectory = file }; // a directory cannot be made there
        symbols.Snapshot();
        var set = new SampleSet { PeriodNanos = 1_000_000, Records = 1 };
        set.Add(1, [code], 1_000_000, NativeCode.LatestEpoch);
        var b = NativeProfileConverter.Convert(set, symbols, "cpu");
        Assert.Equal(1, b.SampleCount);
        var issue = Assert.Single(b.Quality!.Issues, i => i.Kind == QualityIssueKind.CodeNotSaved);
        Assert.False(issue.Degrades);
        Assert.Contains(file, issue.Message);
    }

    [Fact]
    public void CodeReplacedDuringTheConversionIsNotSavedUnderTheOldName()
    {
        var code = Executable(2);
        NativeCode.Clear();
        NativeCode.Retain();
        try
        {
            NativeCode.Register((nint)code, 64, "old");
            NativeCode.Register((nint)(code + Page), 64, "kept");
            var symbols = new LinuxSymbolizer(perfMapPath: "/nonexistent/perf.map");
            symbols.Snapshot();
            Assert.Equal("old", symbols.Resolve(code, false).Function); // the names are read
            Assert.True(symbols.StillRegistered(code));
            new Span<byte>((void*)code, Page).Fill(0x77);
            NativeCode.Register((nint)code, 64, "old");
            Assert.False(symbols.StillRegistered(code));
            CodeDump.Function[] functions = [new(code, code + 64, "old"), new(code + Page, code + Page + 64, "kept")];
            var saved = CodeDump.Write(_dir, "x", functions, (code, code + 2 * Page), symbols.StillRegistered)!.Value;
            Assert.Equal(["kept"], saved.Functions.Select(f => f.Name));
            Assert.False(ElfFile.TryRead(saved.Path)!.Symbols.TryFind(code, out _, out _));
            NativeCode.Clear();
            Assert.Null(CodeDump.Write(_dir, "x", functions, (code, code + 2 * Page), symbols.StillRegistered));
        }
        finally { NativeCode.Release(); }
    }

    [Fact]
    public void LongMappingNameStaysAFileName()
    {
        var code = Executable(1);
        var saved = CodeDump.Write(_dir, "/" + new string('m', 1000), [new(code, code + 64, "f")], (code, code + Page))!.Value;
        Assert.True(File.Exists(saved.Path));
    }

    [Theory]
    [InlineData("new")]
    [InlineData("old")] // generated again under its name: other code all the same
    public void ReplacedCodeIsNotShownAsTheCodeThatReplacedIt(string second)
    {
        var code = Executable(1);
        NativeCode.Clear();
        NativeCode.Retain();
        try
        {
            NativeCode.Register((nint)code, 64, "old");
            new Span<byte>((void*)code, Page).Fill(0x77);
            NativeCode.Register((nint)code, 64, second);
            var p = Convert("cpu", (code, 0), (code, 1));
            var got = Disassembled(p);
            Assert.Equal(2, got.Count);
            Assert.Contains(("old", null, null), got);
            Assert.Contains((second, second, (byte?)0x77), got);
            // pprof -disasm goes by the address alone: only the code that is there now may have it.
            Assert.Equal([0UL, code], p.Location.Select(l => l.Address).Order());
        }
        finally { NativeCode.Release(); }
    }

    [Fact]
    public void CallsInReplacedCodeSayNothingAboutOlderStacks()
    {
        Assert.SkipUnless(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64, "the test code is x86-64");
        var code = Executable(1);
        NativeCode.Clear();
        NativeCode.Retain();
        try
        {
            NativeCode.Register((nint)(code + 0x200), 64, "callee");
            NativeCode.Register((nint)code, 64, "old");
            var call = (byte*)code + 0x10; // call +0x200, in the code that comes later
            call[0] = 0xE8;
            *(int*)(call + 1) = 0x200 - 0x15;
            NativeCode.Register((nint)code, 64, "new");
            var symbols = new LinuxSymbolizer(perfMapPath: "/nonexistent/perf.map");
            symbols.Snapshot();
            symbols.Resolve(code, false);
            Assert.Equal(code + 0x200, symbols.CallTarget(code + 0x15, 1));
            Assert.Null(symbols.CallTarget(code + 0x15, 0));
        }
        finally { NativeCode.Release(); }
    }
}
