using System.Diagnostics;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;

namespace DotNetPprof.Tests;

// Pprof.Start allows one recording per process: these tests run one at a time.
[CollectionDefinition(nameof(LifecycleState), DisableParallelization = true)]
public sealed class LifecycleState;

/// <summary>How a recording behaves inside the app: stop on a UI thread, failed writes, a start after a failure.</summary>
[Collection(nameof(LifecycleState))]
public sealed class LifecycleTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-lifecycle-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static void Spin(TimeSpan time)
    {
        var sw = Stopwatch.StartNew();
        ulong x = 1;
        while (sw.Elapsed < time) x = x * 6364136223846793005 + 1;
        GC.KeepAlive(x);
    }

    /// <summary>
    /// A context like WPF's or WinForms': continuations posted to it run only when its thread pumps, which it does
    /// not while it waits in Dispose.
    /// </summary>
    private sealed class BlockedUiContext : SynchronizationContext
    {
        private int _posted;
        public int Posted => _posted;
        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posted);
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("wall")]
    [InlineData("allocs")]
    public void DisposeOnUiThreadDoesNotHang(string kind)
    {
        var path = Path.Combine(_dir, kind + ".pb.gz");
        var options = kind switch
        {
            "cpu" => new PprofOptions { Cpu = path },
            "wall" => new PprofOptions { Wall = path },
            _ => new PprofOptions { Allocs = path },
        };
        var context = new BlockedUiContext();
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                var session = Pprof.Start(options);
                Spin(TimeSpan.FromMilliseconds(100));
                session.Dispose();
            }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), $"Dispose did not return; {context.Posted} continuations wait for the UI thread");
        Assert.Null(error);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void FailedWriteKeepsTheOthersAndRemovesTheStaleFile()
    {
        // The cpu path is a directory: it cannot be written. The wall path holds the file of an earlier run.
        var cpu = Directory.CreateDirectory(Path.Combine(_dir, "cpu-is-a-directory")).FullName;
        var wall = Path.Combine(_dir, "wall.pb.gz");
        File.WriteAllText(wall, "old");

        var session = Pprof.Start(new PprofOptions { Cpu = cpu, Wall = wall });
        Spin(TimeSpan.FromMilliseconds(100));
        var result = session.Stop(); // must not throw

        Assert.False(result.Succeeded);
        var cpuOut = Assert.Single(result.Outputs, o => o.Kind == ProfileKind.Cpu);
        Assert.False(cpuOut.Written);
        Assert.NotNull(cpuOut.Error);
        Assert.True(Assert.Single(result.Outputs, o => o.Kind == ProfileKind.Wall).Written);
        // The wall profile replaced the old file: a gzip file, not "old".
        var bytes = File.ReadAllBytes(wall);
        Assert.True(bytes.Length > 3 && bytes[0] == 0x1f && bytes[1] == 0x8b);
        // No temporary file is left next to either path.
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void WriteBelowAFileIsReportedNotThrown()
    {
        // A file where the directory should be: the profile cannot be written below it.
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "x");
        var cpu = Path.Combine(blocker, "cpu.pb.gz");
        var session = Pprof.Start(new PprofOptions { Cpu = cpu });
        var result = session.Stop();
        Assert.False(Assert.Single(result.Outputs).Written);
    }

    [Fact]
    public void DisposeNeverThrowsAndStartWorksAfterAFailure()
    {
        var cpu = Directory.CreateDirectory(Path.Combine(_dir, "dir")).FullName;
        var session = Pprof.Start(new PprofOptions { Cpu = cpu });
        session.Dispose();
        session.Dispose(); // twice is fine

        var next = Path.Combine(_dir, "next.pb.gz");
        using (Pprof.Start(new PprofOptions { Cpu = next })) Spin(TimeSpan.FromMilliseconds(100));
        Assert.True(File.Exists(next));
    }

    [Fact]
    public async Task StopAsyncReportsWhatWasWritten()
    {
        var cpu = Path.Combine(_dir, "cpu.pb.gz");
        var wall = Path.Combine(_dir, "sub", "wall.pb.gz");
        var session = Pprof.Start(new PprofOptions { Cpu = cpu, Wall = wall });
        Spin(TimeSpan.FromMilliseconds(100));
        var result = await session.StopAsync();
        Assert.True(result.Succeeded);
        Assert.Equal([cpu, wall], result.Outputs.Select(o => o.Path));
        Assert.True(File.Exists(cpu));
        Assert.True(File.Exists(wall));
        Assert.Same(result, await session.StopAsync());
    }
}

/// <summary>A child process the app starts while sampling is not in the app's profiles.</summary>
[Collection(nameof(LifecycleState))]
public sealed class ChildProcessTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]   // a kernel before 5.13: the pid of each record leaves the child out
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void ChildProcessSamplesAreLeftOut(bool offCpu, bool inheritThread)
    {
        var mode = offCpu ? PerfMode.OffCpu : PerfMode.Cpu;
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        Assert.SkipWhen(File.Exists("/bin/sh") == false, "needs /bin/sh");
        var source = new PerfEventSource(1_000_000, 64, null, mode, withPreempted: offCpu) { InheritThread = inheritThread };
        try { source.Start(); }
        catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); }
        int child;
        SampleSet set;
        try
        {
            // A busy child (on CPU) that also sleeps (context switches).
            using var p = Process.Start(new ProcessStartInfo("/bin/sh", "-c \"i=0; while [ $i -lt 300000 ]; do i=$((i+1)); done; sleep 0.05; sleep 0.05\""))!;
            child = p.Id;
            p.WaitForExit();
        }
        finally
        {
            set = source.Stop();
        }
        Assert.DoesNotContain(set.Stacks, s => s.Tid == child);
        if (source.AllOffCpu is { } all) Assert.DoesNotContain(all.Stacks, s => s.Tid == child);
    }
}

[Collection(nameof(LifecycleState))]
public sealed class OutputPathTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-path-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static void Spin(TimeSpan time)
    {
        var sw = Stopwatch.StartNew();
        ulong x = 1;
        while (sw.Elapsed < time) x = x * 6364136223846793005 + 1;
        GC.KeepAlive(x);
    }

    private static string ProfileType(string path)
    {
        using var gz = new System.IO.Compression.GZipStream(File.OpenRead(path), System.IO.Compression.CompressionMode.Decompress);
        var p = Perftools.Profiles.Profile.Parser.ParseFrom(gz);
        return p.StringTable[(int)p.SampleType[^1].Type];
    }

    [Fact]
    public void OutputPathsAreFixedAtStart()
    {
        // A relative path is where the start was: a later change of the current directory does not move it onto another profile.
        var a = Directory.CreateDirectory(Path.Combine(_dir, "A")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_dir, "B")).FullName;
        var cwd = Environment.CurrentDirectory;
        PprofResult result;
        IReadOnlyList<string> paths;
        try
        {
            Environment.CurrentDirectory = a;
            a = Environment.CurrentDirectory; // macOS: /var/folders/... is /private/var/folders/...
            var session = Pprof.Start(new PprofOptions { Cpu = "x.pb.gz", Wall = Path.Combine(b, "x.pb.gz") });
            paths = session.Paths;
            Spin(TimeSpan.FromMilliseconds(100));
            Environment.CurrentDirectory = b;
            result = session.Stop();
        }
        finally { Environment.CurrentDirectory = cwd; }

        Assert.Equal([Path.Combine(a, "x.pb.gz"), Path.Combine(b, "x.pb.gz")], paths);

        Assert.True(result.Succeeded);
        Assert.Equal([Path.Combine(a, "x.pb.gz"), Path.Combine(b, "x.pb.gz")], result.Outputs.Select(o => o.Path));
        Assert.Equal("cpu", ProfileType(Path.Combine(a, "x.pb.gz")));
        Assert.Equal("wall", ProfileType(Path.Combine(b, "x.pb.gz")));
    }

    [Fact]
    public void FailedStaleDeletionIsReported()
    {
        // An older file the OS will not let go of: on Windows, open in another handle; elsewhere, in a read-only directory.
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "locked")).FullName;
        var path = Path.Combine(dir, "cpu.pb.gz");
        File.WriteAllText(path, "old");
        FileStream? handle = null;
        if (OperatingSystem.IsWindows()) handle = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        else
        {
            Assert.SkipWhen(Environment.IsPrivilegedProcess, "root may delete in a read-only directory");
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        PprofResult result;
        try
        {
            var session = Pprof.Start(new PprofOptions { Cpu = path });
            Spin(TimeSpan.FromMilliseconds(100));
            result = session.Stop(); // must not throw
        }
        finally
        {
            handle?.Dispose();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var output = Assert.Single(result.Outputs);
        Assert.False(output.Written);
        Assert.NotNull(output.StaleFileError);
        Assert.Equal("old", File.ReadAllText(path)); // still there, and the result says it is not this recording's
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp"));
    }

    [Fact]
    public void FailedWriteWithoutOldFileHasNoStaleError()
    {
        var cpu = Directory.CreateDirectory(Path.Combine(_dir, "cpu-dir")).FullName; // a directory, not a file: nothing to delete
        var output = Assert.Single(Pprof.Start(new PprofOptions { Cpu = cpu }).Stop().Outputs);
        Assert.False(output.Written);
        Assert.Null(output.StaleFileError);
    }

    [Fact]
    public void TwoProfilesAtOnePathAreRefusedAtTheStart()
    {
        var dir = Path.GetTempPath();
        var e = Assert.Throws<ArgumentException>(() => Pprof.Start(new PprofOptions
        {
            Cpu = Path.Combine(dir, "shared.pb.gz"),
            Wall = Path.Combine(dir, ".", "shared.pb.gz"), // the same file, spelled otherwise
        }));
        Assert.Contains("cpu and wall", e.Message);
        // Nothing was started: the next start works.
        var path = Path.Combine(Directory.CreateTempSubdirectory("dotnet-pprof-path-").FullName, "cpu.pb.gz");
        Assert.True(Pprof.Start(new PprofOptions { Cpu = path }).Stop().Succeeded);
    }
}

/// <summary>A start that fails leaves nothing open behind it.</summary>
[Collection(nameof(LifecycleState))]
public sealed class FailedStartTests
{
    private static int PerfDescriptors() => Directory.EnumerateFileSystemEntries("/proc/self/fd").Count(fd =>
    {
        try { return new FileInfo(fd).LinkTarget?.Contains("perf_event") == true; }
        catch (IOException) { return false; }
    });

    [Fact]
    public void FailedRingBufferMapLeaksNoDescriptor()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        // perf_event_open must work here; only the mmap of the ring buffer fails (as over kernel.perf_event_mlock_kb).
        var probe = new PerfEventSource(1_000_000, 64, null);
        try { probe.Start(); }
        catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); }
        probe.Stop();

        var before = PerfDescriptors();
        PerfEventSource.TestMmapErrno = 1; // EPERM
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var source = new PerfEventSource(1_000_000, 64, null);
                var e = Assert.Throws<ProfilerUnavailableException>(source.Start);
                Assert.Contains("mmap", e.Message);
            }
        }
        finally { PerfEventSource.TestMmapErrno = null; }
        Assert.Equal(before, PerfDescriptors());
    }

    [Fact]
    public void RingBufferShrinksToTheLockedMemoryLimit()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        var probe = new PerfEventSource(1_000_000, 64, null);
        try { probe.Start(); }
        catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); }
        probe.Stop();

        var before = PerfDescriptors();
        PerfEventSource.TestMaxDataPages = 64; // 256 KB with 4 KB pages: the larger buffers are refused
        try
        {
            var source = new PerfEventSource(1_000_000, 256, null, minDataPages: 32);
            source.Start();
            Assert.Equal(64, source.DataPages);
            var set = source.Stop();
            Assert.Contains(set.Notes, n => n.Kind == QualityIssueKind.BufferReduced && !n.Degrades && n.Message.Contains("reduced"));
        }
        finally { PerfEventSource.TestMaxDataPages = null; }
        Assert.Equal(before, PerfDescriptors());
    }
}

/// <summary>A start that fails on an option, and a recording nobody waits for any more, leave the profiler free.</summary>
[Collection(nameof(LifecycleState))]
public sealed class AbortTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-abort-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void BadOptionLeavesNoRecordingRunning()
    {
        Assert.Throws<ArgumentException>(() => Pprof.Start(new() { Wall = Path.Combine(_dir, "wall.pb.gz"), CodeDirectory = "" }));
        Assert.Null(Pprof.Stop()); // nothing to stop: no recording was started

        var next = Path.Combine(_dir, "next.pb.gz");
        var result = Pprof.Start(new() { Wall = next }).Stop();
        Assert.True(result.Outputs.Single().Written, result.Outputs.Single().Error?.ToString());
    }

    [Fact]
    public async Task CancelledRequestStartsNothing()
    {
        using var gcs = new InducedGcCounter();
        var forced = await gcs.InducedSoFarAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PprofCollector.CollectAsync(ProfileKind.Heap, TimeSpan.FromSeconds(1), new CancellationToken(true)));
        Assert.Equal(forced, await gcs.InducedSoFarAsync());
    }

    [Theory]
    [InlineData(ProfileKind.Heap)]
    [InlineData(ProfileKind.Allocs)]
    [InlineData(ProfileKind.Cpu)]
    public async Task CancelledRecordingIsDiscarded(ProfileKind kind)
    {
        using var gcs = new InducedGcCounter();
        var forced = await gcs.InducedSoFarAsync();
        var temp = TraceFiles();
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PprofCollector.CollectAsync(kind, TimeSpan.FromSeconds(30), cts.Token));
        // The heap profile's full GC runs only to make a profile; a discarded recording does not pay for it.
        Assert.Equal(forced, await gcs.InducedSoFarAsync());
        Assert.Equal(temp, TraceFiles()); // its trace file is gone
        // And the profiler is free again.
        var profile = await PprofCollector.CollectAsync(kind, TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
        Assert.NotNull(profile);
        // The counter sees the GC that a heap profile does force.
        if (kind == ProfileKind.Heap) Assert.Equal(forced + 1, await gcs.InducedSoFarAsync());
    }

    private static string[] TraceFiles() =>
        [.. Directory.EnumerateFiles(Path.GetTempPath(), $"dotnet-pprof-{Environment.ProcessId}-*.nettrace").Order()];
}

/// <summary>The profiles of one EventPipe trace: one that fails to convert does not take the others with it.</summary>
[Collection(nameof(LifecycleState))]
public sealed class PartialConversionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-partial-").FullName;

    public void Dispose()
    {
        EventPipeRecording.ConvertHook = null;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void FailedConversionKeepsTheOtherProfiles()
    {
        EventPipeRecording.ConvertHook = (kind, log, lines, window) =>
            kind == ProfileKind.Heap ? throw new InvalidOperationException("heap conversion failed (test)") : ProfileConverter.Convert(kind, log, lines, window);
        var allocs = Path.Combine(_dir, "allocs.pb.gz");
        var mutex = Path.Combine(_dir, "mutex.pb.gz");
        var heap = Path.Combine(_dir, "heap.pb.gz");
        var result = Pprof.Start(new() { Allocs = allocs, Mutex = mutex, Heap = heap }).Stop();

        Assert.True(result.Outputs.Single(o => o.Kind == ProfileKind.Allocs).Written);
        Assert.True(result.Outputs.Single(o => o.Kind == ProfileKind.Mutex).Written);
        Assert.True(File.Exists(allocs) && File.Exists(mutex));
        var failed = result.Outputs.Single(o => o.Kind == ProfileKind.Heap);
        Assert.False(failed.Written);
        Assert.Contains("heap conversion failed", failed.Error!.Message);
        Assert.False(File.Exists(heap));
    }
}
