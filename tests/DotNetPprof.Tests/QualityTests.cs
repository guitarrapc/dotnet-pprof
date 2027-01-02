using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Symbols;
using DotNetPprof.Proto;
using Perftools.Profiles;

namespace DotNetPprof.Tests;

/// <summary>What <see cref="PprofOutput.Quality"/> says about a recording, and that the profile's comments say the same.</summary>
[Collection(nameof(LifecycleState))]
public sealed class QualityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-quality-").FullName;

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

    private static string[] Comments(string path)
    {
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        var p = Profile.Parser.ParseFrom(gz);
        return p.Comment.Select(c => p.StringTable[(int)c]).ToArray();
    }

    private static bool OsSamplerWorks()
    {
        if (!OperatingSystem.IsLinux()) return false;
        var probe = new PerfEventSource(1_000_000, 64, null);
        try { probe.Start(); }
        catch (ProfilerUnavailableException) { return false; }
        probe.Stop();
        return true;
    }

    private static void AssertCommentsHaveIssues(PprofOutput output)
    {
        var comments = Comments(output.Path);
        foreach (var issue in output.Quality!.Issues)
            Assert.Contains(comments, c => c.EndsWith(issue.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void OsCpuProfileHasItsSamplesAndLoss()
    {
        Assert.SkipUnless(OsSamplerWorks(), "perf_event_open is refused here");
        var path = Path.Combine(_dir, "cpu.pb.gz");
        var session = Pprof.Start(new PprofOptions { Cpu = path, CpuSampler = CpuSampler.Os });
        Spin(TimeSpan.FromMilliseconds(300));
        var output = Assert.Single(session.Stop().Outputs);

        Assert.True(output.Written);
        var quality = Assert.IsType<RecordingQuality>(output.Quality);
        Assert.Equal(ProfileSource.Os, quality.Source);
        Assert.True(quality.Samples > 0);
        Assert.InRange(quality.Duration, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(30));
        Assert.NotNull(quality.LossRatio);
        Assert.DoesNotContain(quality.Issues, i => i.Kind == QualityIssueKind.SamplerFallback);
        AssertCommentsHaveIssues(output);
    }

    /// <summary>The share of a function, the top entry included, can be wrong: the profile must say so, to a reader and to a program.</summary>
    private static void AssertSaysTheSharesMayBeWrong(PprofOutput output)
    {
        var quality = output.Quality!;
        Assert.Equal(QualityLevel.Degraded, quality.Level);
        var issue = Assert.Single(quality.Issues, i => i.Kind == QualityIssueKind.RuntimeSampler);
        Assert.True(issue.Degrades);
        Assert.StartsWith("How to read this cpu profile: as a rough guide only. ", issue.Message);
        Assert.Contains("A thread that only waits can show as busy, the total can be too high", issue.Message);
        Assert.Contains(Comments(output.Path), c => c == "dotnet-pprof: " + issue.Message);
    }

    private static void AssertSaysTheLimit(PprofOutput output, string start)
    {
        var issue = Assert.Single(output.Quality!.Issues, i => i.Kind == QualityIssueKind.RuntimeSampler);
        Assert.True(issue.Degrades);
        Assert.StartsWith(start, issue.Message);
        // On Windows arm64 there is no better sampler: the message says so. Elsewhere it names the better profile.
        if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64) Assert.Contains("not a fault of your setup", issue.Message);
        Assert.Contains("The share of shorter code is only a guide, the top entry too: a cheap call that runs often", issue.Message);
        Assert.Contains("in a run without the profiler", issue.Message);
        Assert.Contains(Comments(output.Path), c => c == "dotnet-pprof: " + issue.Message);
    }

    // Reading the CPU time of the threads is slow on macOS, and this process has many: there the profile is Degraded
    // for it, which is what it should say.
    private static bool ReadTooSeldom(RecordingQuality quality) =>
        quality.Issues.Any(i => i.Degrades && i.Message.Contains("The CPU time of the threads could be read only every "));

    private PprofOutput RuntimeCpu()
    {
        var path = Path.Combine(_dir, "cpu.pb.gz");
        var session = Pprof.Start(new PprofOptions { Cpu = path, CpuSampler = CpuSampler.Runtime });
        Spin(TimeSpan.FromMilliseconds(300));
        return Assert.Single(session.Stop().Outputs);
    }

    [Fact]
    public void RuntimeSamplerIsDegradedAlsoWithTheCpuTimeOfTheOs()
    {
        var output = RuntimeCpu();

        var quality = Assert.IsType<RecordingQuality>(output.Quality);
        Assert.Equal(ProfileSource.Runtime, quality.Source);
        Assert.True(quality.Samples > 0);
        Assert.Equal(0, quality.LossRatio); // measured: nothing was dropped
        Assert.DoesNotContain(quality.Issues, i => i.Kind == QualityIssueKind.SamplerFallback); // asked for, so no fallback
        Assert.Contains(Comments(output.Path), c => c.StartsWith("dotnet-pprof: CPU time of each thread from the OS"));
        Assert.Equal(QualityLevel.Degraded, quality.Level);
        if (ReadTooSeldom(quality)) return; // this machine: it says that instead
        AssertSaysTheLimit(output, "How to read this cpu profile: trust the total, the time of each thread, and functions that run for 300 ms or more");
    }

    [Fact]
    public void RuntimeSamplerWithoutTheCpuTimeOfTheOsIsDegraded()
    {
        ThreadCpuLog.TestUnavailable = true;
        PprofOutput output;
        try { output = RuntimeCpu(); }
        finally { ThreadCpuLog.TestUnavailable = false; }

        Assert.True(output.Quality!.Samples > 0);
        AssertSaysTheSharesMayBeWrong(output);
        Assert.Contains("the CPU time that the OS counted for each thread could not be read", output.Quality.Issues.Single(i => i.Kind == QualityIssueKind.RuntimeSampler).Message);
    }

    [Fact]
    public void WallFromTheRuntimeSamplerSaysItsLimit()
    {
        var path = Path.Combine(_dir, "wall.pb.gz");
        PerfEventSource.TestMmapErrno = 1; // no OS sampler (Linux): elsewhere the wall profile is the runtime's anyway
        PprofResult result;
        try
        {
            var session = Pprof.Start(new PprofOptions { Wall = path });
            Spin(TimeSpan.FromMilliseconds(200));
            result = session.Stop();
        }
        finally { PerfEventSource.TestMmapErrno = null; }

        var output = Assert.Single(result.Outputs);
        Assert.True(output.Written, output.Error?.Message);
        Assert.Equal(ProfileSource.Runtime, output.Quality!.Source);
        AssertSaysTheLimit(output, "How to read this wall profile: "); // a machine without a free core can leave holes
        Assert.Contains(Comments(output.Path), c => c.StartsWith("dotnet-pprof wall: ") && c.Contains("without a sample"));
    }

    [Theory]
    [InlineData(0, "trust waits and functions that last 300 ms or more", null)]
    [InlineData(60, "trust waits and functions that last 300 ms or more", "For 6 % of the time of the threads the runtime took no sample")]
    [InlineData(200, "as a rough guide only. ", "For 20 % of the time of the threads the runtime took no sample")]
    public void WallSaysHowMuchTimeIsMissing(long missingMs, string expected, string? missing)
    {
        var b = new DotNetPprof.Proto.ProfileBuilder().WithQuality(ProfileSource.Runtime);
        RuntimeSamplerNote.AddWall(b, (1000 - missingMs) * 1_000_000, missingMs * 1_000_000);
        var issue = Assert.Single(b.Quality!.Issues);
        Assert.True(issue.Degrades);
        Assert.StartsWith("How to read this wall profile: " + expected, issue.Message);
        if (missing is null) Assert.DoesNotContain("took no sample", issue.Message);
        else Assert.Contains(missing, issue.Message);
    }

    [Fact]
    public void ProfileThatCouldNotBeWrittenIsNotReportedAsWritten()
    {
        var path = Path.Combine(_dir, "wall.pb.gz");
        var stderr = Console.Error;
        var captured = new StringWriter();
        PerfEventSource.TestMmapErrno = 1; // no OS sampler (Linux): a degraded profile on every OS
        PprofResult result;
        try
        {
            Console.SetError(captured);
            var session = Pprof.Start(new PprofOptions { Wall = path });
            Directory.CreateDirectory(path); // in the way of the file
            Spin(TimeSpan.FromMilliseconds(100));
            result = session.Stop();
        }
        finally
        {
            PerfEventSource.TestMmapErrno = null;
            Console.SetError(stderr);
        }

        var output = Assert.Single(result.Outputs);
        Assert.False(output.Written);
        Assert.Equal(QualityLevel.Degraded, output.Quality!.Level);
        Assert.Contains($"could not write the wall profile to {path}", captured.ToString());
        Assert.DoesNotContain("is written", captured.ToString());
    }

    [Fact]
    public void FallbackToTheRuntimeSamplerIsDegraded()
    {
        Assert.SkipUnless(OsSamplerWorks(), "perf_event_open is refused here");
        var path = Path.Combine(_dir, "cpu.pb.gz");
        var stderr = Console.Error;
        var captured = new StringWriter();
        PerfEventSource.TestMmapErrno = 1; // EPERM: the OS sampler cannot map its buffer, CpuSampler.Auto falls back
        PprofResult result;
        try
        {
            Console.SetError(captured);
            var session = Pprof.Start(new PprofOptions { Cpu = path });
            Spin(TimeSpan.FromMilliseconds(200));
            result = session.Stop();
        }
        finally
        {
            PerfEventSource.TestMmapErrno = null;
            Console.SetError(stderr);
        }

        var output = Assert.Single(result.Outputs);
        Assert.True(result.Succeeded);
        Assert.False(result.AllOk);
        var quality = output.Quality!;
        Assert.Equal(QualityLevel.Degraded, quality.Level);
        Assert.Equal(ProfileSource.Runtime, quality.Source);
        var issue = Assert.Single(quality.Issues, i => i.Kind == QualityIssueKind.SamplerFallback);
        Assert.True(issue.Degrades);
        Assert.Contains("mmap", issue.Message);
        AssertSaysTheLimit(output, "How to read this cpu profile: trust the total, "); // the amounts are the OS's CPU time, also after a fallback
        AssertCommentsHaveIssues(output);
        // stderr says so in one line, and then how to open the file.
        var said = captured.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, said.Length);
        Assert.Contains($"go tool pprof -http=: \"{path}\"", said[1]);
        var line = said[0];
        Assert.Contains("is written, with limits: How to read", line);
        Assert.Contains(path, line);
    }

    [Fact]
    public void ReducedBuffersAloneAreNoDegradation()
    {
        Assert.SkipUnless(OsSamplerWorks(), "perf_event_open is refused here");
        var path = Path.Combine(_dir, "block.pb.gz");
        PerfEventSource.TestMaxDataPages = 128; // the 1 MB switch buffers are refused, 512 KB fit
        PprofResult result;
        try
        {
            PprofSession session;
            try { session = Pprof.Start(new PprofOptions { Block = path }); }
            catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); return; }
            for (var i = 0; i < 20; i++) Thread.Sleep(5);
            result = session.Stop();
        }
        finally { PerfEventSource.TestMaxDataPages = null; }

        var output = Assert.Single(result.Outputs);
        Assert.True(output.Written, output.Error?.Message);
        var quality = output.Quality!;
        var issue = Assert.Single(quality.Issues, i => i.Kind == QualityIssueKind.BufferReduced);
        Assert.False(issue.Degrades);
        if (quality.LossRatio == 0) Assert.Equal(QualityLevel.Ok, quality.Level);
        AssertCommentsHaveIssues(output);
    }

    [Fact]
    public void RefusedProfileStillTellsWhatWasLost()
    {
        var set = new SampleSet { PeriodNanos = 1, Records = 95, Lost = 5 };
        var e = Assert.Throws<ProfileDataLostException>(() => NativeRecording.CheckLoss(ProfileKind.Block, set, "context switch records"));
        var quality = Assert.IsType<RecordingQuality>(e.Quality);
        Assert.Equal(0.05, quality.LossRatio!.Value, 3);
        Assert.Equal(QualityLevel.Degraded, quality.Level);
        Assert.Equal(QualityIssueKind.RecordsLost, Assert.Single(quality.Issues).Kind);

        // Within the limit: written, nothing thrown.
        NativeRecording.CheckLoss(ProfileKind.Block, new SampleSet { PeriodNanos = 1, Records = 999, Lost = 1 }, "context switch records");
    }

    /// <summary>
    /// Off-CPU switch records as the reader sees them: <paramref name="blocked"/> and <paramref name="preempted"/>
    /// finished intervals, then records lost while <paramref name="blockedInFlight"/> blocked and
    /// <paramref name="preemptedInFlight"/> preempted threads were still off the CPU.
    /// </summary>
    private static (SampleSet Block, SampleSet Wall) Switches(int blocked, int preempted, int blockedInFlight, int preemptedInFlight)
    {
        var records = new List<(ulong, PerfEventSource.SwitchKind, int, ulong[]?)>();
        ulong time = 1000;
        var tid = 100;
        ulong[] stack = [0x1000, 0x2000];
        void Off(bool isPreempted)
        {
            records.Add((time, PerfEventSource.SwitchKind.OutSample, tid, stack));
            records.Add((time, isPreempted ? PerfEventSource.SwitchKind.OutPreempted : PerfEventSource.SwitchKind.Out, tid, null));
        }
        for (var i = 0; i < blocked + preempted; i++, tid++)
        {
            Off(isPreempted: i >= blocked);
            records.Add((time += 10, PerfEventSource.SwitchKind.In, tid, null));
            time += 10;
        }
        for (var i = 0; i < blockedInFlight + preemptedInFlight; i++, tid++, time += 10) Off(isPreempted: i >= blockedInFlight);
        records.Add((time += 10, PerfEventSource.SwitchKind.Lost, 0, null));

        using var source = new PerfEventSource(1_000_000, 64, null, PerfMode.OffCpu, withPreempted: true);
        source.TestReplay(records);
        var block = source.Stop();
        return (block, source.AllOffCpu!);
    }

    [Fact]
    public void WallAcceptsWhenOnlyBlockExceedsLossLimit()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        // 1 blocked interval of 50 is left out (2 %), 1 of 1000 off-CPU intervals (0.1 %).
        var (block, wall) = Switches(blocked: 49, preempted: 950, blockedInFlight: 1, preemptedInFlight: 0);
        Assert.Equal(1, block.Discarded);
        Assert.Equal(1, wall.Discarded);
        Assert.Equal(0.02, block.DiscardedRatio, 3);
        Assert.Equal(0.001, wall.DiscardedRatio, 4);
        var cpu = new SampleSet { PeriodNanos = 1_000_000, Records = 1000 };
        Assert.Throws<ProfileDataLostException>(() => NativeRecording.CheckLosses(ProfileKind.Block, cpu, block, wall));
        NativeRecording.CheckLosses(ProfileKind.Wall, cpu, block, wall); // written: wall is judged by its own intervals
    }

    [Fact]
    public void WallLossIncludesPreemptedIntervals()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        // Only preempted threads were off the CPU at the loss: block loses nothing, wall 20 of 1119 intervals (1.8 %).
        var (block, wall) = Switches(blocked: 100, preempted: 999, blockedInFlight: 0, preemptedInFlight: 20);
        Assert.Equal(0, block.Discarded);
        Assert.Equal(20, wall.Discarded);
        Assert.Equal(20.0 / 1119, wall.DiscardedRatio, 4);
        var cpu = new SampleSet { PeriodNanos = 1_000_000, Records = 1000 };
        NativeRecording.CheckLosses(ProfileKind.Block, cpu, block, wall);
        var e = Assert.Throws<ProfileDataLostException>(() => NativeRecording.CheckLosses(ProfileKind.Wall, cpu, block, wall));
        Assert.Equal(20.0 / 1119, e.Quality!.LossRatio!.Value, 4);
    }

    [Fact]
    public void WallLossUsesAllOffCpuDenominator()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        var (block, wall) = Switches(blocked: 10, preempted: 90, blockedInFlight: 0, preemptedInFlight: 0);
        // Same record stream, so the same records and losses; each set has its own intervals.
        Assert.Equal(block.Records, wall.Records);
        Assert.Equal(block.Lost, wall.Lost);
        Assert.Equal(10, block.Samples);
        Assert.Equal(100, wall.Samples);
    }

    private static RecordingQuality Converted(params (SampleSet Set, string? State)[] parts)
    {
        var symbols = new LinuxSymbolizer(perfMapPath: "/nonexistent/perf.map");
        return NativeProfileConverter.Convert(parts, symbols, "wall", "test").Quality!;
    }

    [Fact]
    public void AnAppWithLittleToDoIsToldToRecordUnderLoad()
    {
        static ProfileBuilder Cpu(double cpuSeconds)
        {
            var b = new ProfileBuilder().WithQuality(ProfileSource.Os).AddSampleType("samples", "count").AddSampleType("cpu", "nanoseconds");
            b.AddSample([b.Location("Work")], [1, (long)(cpuSeconds * 1e9)]);
            b.SetTime(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10)).NoteLittleCpu();
            return b;
        }
        Assert.Null(Cpu(2.6).Quality!.Hint);
        var idle = Cpu(0.4).Quality!;
        Assert.Contains("only 0.40 s of CPU time in 10.0 s", idle.Hint);
        Assert.Equal(QualityLevel.Ok, idle.Level); // the values are right
    }

    private static string FrameNamesLeft(string stack, string? main = null)
    {
        // "libc!start [libcoreclr.so] Main": root first. A name in brackets has no symbols and is its file's; "file!name" has one; the rest is JIT code.
        var mappings = new Dictionary<string, CodeMapping>();
        CodeMapping Mapping(string file) => mappings.TryGetValue(file, out var m) ? m : mappings[file] = new CodeMapping { Start = 0, Limit = 1, FileOffset = 0, File = "/usr/lib/" + file };
        var frames = stack.Split(' ').Reverse().Select(name => name.Replace('~', ' ')).Select(name =>
            name.StartsWith('[') ? new ResolvedFrame(Mapping(name[1..^1]), name, name, Unnamed: true)
            : name.Contains('!') ? new ResolvedFrame(Mapping(name.Split('!')[0]), name, name)
            : new ResolvedFrame(null, name, name)).ToArray();
        var kept = RuntimeFrames.Remove([.. Enumerable.Range(0, frames.Length).Select(i => (ulong)i)], (address, _) => frames[address], main is null ? null : Mapping(main), main?.EndsWith(".exe", StringComparison.Ordinal) == true);
        return string.Join(' ', kept.Reverse().Select(i => frames[i].Function.Replace(' ', '~')));
    }

    [Theory]
    // The start of the app and of a pool thread.
    [InlineData("[dotnet] libc.so.6!main [dotnet] [libhostfxr.so] libhostpolicy.so!corehost_main [libcoreclr.so] [libcoreclr.so] Main Work", "dotnet", "Main Work")]
    [InlineData("[dyld] [Shop] [libhostfxr.dylib] [libcoreclr.dylib] Main [libcoreclr.dylib] [libcoreclr.dylib] [libsystem_kernel.dylib]", "Shop", "Main [libcoreclr.dylib] [libsystem_kernel.dylib]")]
    [InlineData("[ntdll.dll] [KERNEL32.DLL] [Shop.exe] [hostfxr.dll] [hostpolicy.dll] [coreclr.dll] Main Work [coreclr.dll] [KERNELBASE.dll] [ntdll.dll]", "Shop.exe", "Main Work [coreclr.dll] [KERNELBASE.dll] [ntdll.dll]")]
    [InlineData("[ntdll.dll] [KERNEL32.DLL] [coreclr.dll] [coreclr.dll] StartCallback Work", "Shop.exe", "StartCallback Work")]
    // Assemblies and programs of the app whose names begin like those of the runtime or the OS.
    [InlineData("[ntdll.dll] [kernel32.dll] Kernel32.Interop.dll!Start Work", "Shop.exe", "Kernel32.Interop.dll!Start Work")]
    [InlineData("coreclr-tools.exe!Main coreclr.Tools.dll!Run Work", "Shop.exe", "coreclr-tools.exe!Main coreclr.Tools.dll!Run Work")]
    [InlineData("[dotnet] ld.Tools.dll!Start libc.Interop.dll!Run Work", "dotnet", "ld.Tools.dll!Start libc.Interop.dll!Run Work")]
    [InlineData("[ntdll.dll] coreclr.dll!Tool.Main Work", "Shop.exe", "coreclr.dll!Tool.Main Work")]
    // A file name of another OS says nothing.
    [InlineData("libc.so.6!start coreclr.dll!Tool.Main kernel32.dll!Shim.Run Work", "dotnet", "coreclr.dll!Tool.Main kernel32.dll!Shim.Run Work")]
    [InlineData("[ntdll.dll] [libc.so] Work", "Shop.exe", "[libc.so] Work")]
    [InlineData("libc.so.6!start [coreclr.dll] [kernel32.dll] [kernel32.dll] Work", "dotnet", "[coreclr.dll] [kernel32.dll] [kernel32.dll] Work")]
    [InlineData("ld-linux-x86-64.so.2!_start libc-2.31.so!main Main", "dotnet", "Main")]
    [InlineData("ld-musl-x86_64.so.1!start [libcoreclr.so] Main", "dotnet", "Main")]
    [InlineData("libc.so.6!start libc-tools.so!Run ld-plugin!Start Work", "dotnet", "libc-tools.so!Run ld-plugin!Start Work")]
    [InlineData("libc.so.6!start libc.socket.dll!App.Start Work", "dotnet", "libc.socket.dll!App.Start Work")]
    [InlineData("libc.so.6!start libc-2.Tools.dll!Run Work", "dotnet", "libc-2.Tools.dll!Run Work")]
    [InlineData("libc.so.6!start libc.sources!Run Work", "dotnet", "libc.sources!Run Work")]
    [InlineData("libc.so.6!start ld-2.so.exe!Run Work", "dotnet", "ld-2.so.exe!Run Work")]
    [InlineData("libc.so.6!start libc.socket!Run Work", "dotnet", "libc.socket!Run Work")]
    [InlineData("libc.so.6!start ld-linux-tools!Run Work", "dotnet", "ld-linux-tools!Run Work")]
    [InlineData("libc.so.6!start libc-2.solver!Run Work", "dotnet", "libc-2.solver!Run Work")]
    [InlineData("ld-2.31.so!_start libc.musl-x86_64.so.1!main libpthread.so.0!start_thread libdyld.dylib!start Main", "dotnet", "Main")]
    // The runtime's own threads: one row for each library.
    [InlineData("[ntdll.dll] [KERNEL32.DLL] [coreclr.dll] [coreclr.dll] [clrjit.dll] [clrjit.dll]", "Shop.exe", "[ntdll.dll] [KERNEL32.DLL] [coreclr.dll] [clrjit.dll]")]
    [InlineData("libc.so.6!clone3 [libcoreclr.so] [libcoreclr.so] [libclrjit.so] [libclrjit.so] libc.so.6!memset", "dotnet", "libc.so.6!clone3 [libcoreclr.so] [libclrjit.so] libc.so.6!memset")]
    // Other native code keeps every frame, also when its name begins like libc's or it has no names.
    [InlineData("libc.so.6!clone3 [libcrypto.so.3] [libcrypto.so.3] Callback", "dotnet", "[libcrypto.so.3] [libcrypto.so.3] Callback")]
    // A program with names that hosts .NET: its frames are the app's.
    [InlineData("libc.so.6!start Game!main Game!Update [libcoreclr.so] Script", "Game", "Game!main Game!Update [libcoreclr.so] Script")]
    // The outer callers are missing: nothing says that this is the start.
    [InlineData("[truncated] Work [libcoreclr.so] [libcoreclr.so]", "dotnet", "[truncated] Work [libcoreclr.so]")]
    [InlineData("[libcoreclr.so]", "dotnet", "[libcoreclr.so]")]
    // A stub between two methods goes; time in the stub itself stays where it is.
    [InlineData("Main stub~Thunk Work stub~Thunk", "dotnet", "Main Work stub~Thunk")]
    public void TheRuntimesOwnFramesDoNotHideTheApp(string stack, string main, string left) => Assert.Equal(left, FrameNamesLeft(stack, main));

    [Fact]
    public void ExecutableIsTheFirstMappingWithoutASampleInIt()
    {
        // A web app's main thread only waits: no sample in the executable. pprof names the profile after the first mapping.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the OS sampler is Linux only");
        var symbols = new LinuxSymbolizer(perfMapPath: "/nonexistent/perf.map");
        symbols.Snapshot();
        var line = File.ReadLines("/proc/self/maps").First(l => l.Contains(" r-xp ") && l.Contains("/libc.so"));
        var libc = ulong.Parse(line[..line.IndexOf('-')], System.Globalization.NumberStyles.HexNumber);
        var samples = new SampleSet { PeriodNanos = 1_000_000, Records = 1 };
        samples.Add(1, [libc + 0x1000]);
        using var gz = new System.IO.Compression.GZipStream(new MemoryStream(NativeProfileConverter.Convert(samples, symbols).ToGzipBytes()), System.IO.Compression.CompressionMode.Decompress);
        var p = Perftools.Profiles.Profile.Parser.ParseFrom(gz);
        Assert.Equal(Path.GetFullPath(Environment.ProcessPath!), p.StringTable[(int)p.Mapping[0].Filename]);
        // The sample still points at its own mapping.
        var location = p.Location.Single(l => l.Id == p.Sample[0].LocationId[0]);
        Assert.Contains("/libc.so", p.StringTable[(int)p.Mapping.Single(m => m.Id == location.MappingId).Filename]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrottleDegradesQuality(bool wall)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the OS sampler is Linux only");
        var cpu = new SampleSet { PeriodNanos = 1_000_000, Records = 1, Throttled = wall ? 0 : 1 };
        cpu.Add(1, [SampleSet.KernelFrame]);
        var off = new SampleSet { PeriodNanos = 1, Records = 2, Throttled = wall ? 3 : 0 };
        off.Add(1, [SampleSet.KernelFrame], 500);
        var quality = wall ? Converted((cpu, "running"), (off, "off-cpu")) : Converted((cpu, null));

        Assert.Equal(QualityLevel.Degraded, quality.Level);
        var issue = Assert.Single(quality.Issues, i => i.Kind == QualityIssueKind.Throttled);
        Assert.True(issue.Degrades);
        Assert.Contains(wall ? "throttled the sampling 3 times" : "throttled the sampling 1 times", issue.Message);
    }

    [Fact]
    public void UnthrottledProfileIsOk()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the OS sampler is Linux only");
        var cpu = new SampleSet { PeriodNanos = 1_000_000, Records = 1 };
        cpu.Add(1, [SampleSet.KernelFrame]);
        Assert.Equal(QualityLevel.Ok, Converted((cpu, null)).Level);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DroppedEventsDegradeRuntimeProfiles(bool dropped)
    {
        PprofResult result;
        EventPipeRecording.TestBufferMB = dropped ? 1 : null;
        try
        {
            var session = Pprof.Start(new PprofOptions
            {
                Allocs = Path.Combine(_dir, "allocs.pb.gz"), Mutex = Path.Combine(_dir, "mutex.pb.gz"), Heap = Path.Combine(_dir, "heap.pb.gz"),
            });
            // Every thread writes about 1000 events, more than its first buffer (100 KB) holds: with 1 MB for all of them,
            // threads that are in the trace drop events too. (A thread that never gets a buffer is not in the trace: not counted.)
            using var together = new Barrier(16);
            var threads = Enumerable.Range(0, together.ParticipantCount).Select(_ => new Thread(() =>
            {
                together.SignalAndWait();
                for (var i = 0; i < 2000; i++) GC.KeepAlive(GC.AllocateUninitializedArray<byte>(80_000));
                together.SignalAndWait();
            })).ToArray();
            foreach (var t in threads) t.Start();
            foreach (var t in threads) t.Join();
            result = session.Stop();
        }
        finally { EventPipeRecording.TestBufferMB = null; }

        Assert.True(result.Succeeded);
        Assert.Equal(3, result.Outputs.Count);
        foreach (var output in result.Outputs)
        {
            var quality = output.Quality!;
            AssertCommentsHaveIssues(output);
            if (!dropped)
            {
                Assert.Equal(0, quality.LossRatio);
                Assert.Equal(QualityLevel.Ok, quality.Level);
                Assert.True(quality.UnnamedRatio is null or < 0.01, $"{output.Kind}: {quality}");
                continue;
            }
            Assert.Equal(QualityLevel.Degraded, quality.Level);
            Assert.InRange(quality.LossRatio!.Value, 0.0001, 0.9999);
            Assert.True(Assert.Single(quality.Issues, i => i.Kind == QualityIssueKind.RecordsLost).Degrades);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public void MissingNamesDegradeOnlyWhenTheirEventsWereDropped(int droppedNames)
    {
        var b = new Proto.ProfileBuilder().WithQuality(ProfileSource.Runtime);
        for (var i = 0; i < 3; i++) b.Names.Count(null);
        b.Names.Count("?");
        var loss = new EventPipeLoss(100, 0, droppedNames, Complete: true);
        loss.AddTo(b, ProfileKind.Allocs);
        loss.AddNamesTo(b);

        var quality = b.Quality!;
        Assert.Equal(0.25, quality.UnnamedRatio);
        Assert.Equal(0, quality.LossRatio); // no sample is missing
        Assert.Equal(droppedNames > 0, Assert.Single(quality.Issues).Degrades);
        Assert.Equal(droppedNames > 0 ? QualityLevel.Degraded : QualityLevel.Ok, quality.Level);
    }

    [Fact]
    public void FramesWithoutASymbolAreCountedNotDegrading()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the OS sampler is Linux only");
        var cpu = new SampleSet { PeriodNanos = 1_000_000, Records = 4 };
        cpu.Add(1, [SampleSet.KernelFrame]); // a marker, no frame that could have a name
        for (var i = 0; i < 3; i++) cpu.Add(1, [0x10, 0x20]); // in no mapping
        var quality = Converted((cpu, null));
        Assert.Equal(1, quality.UnnamedRatio);
        Assert.Equal(QualityLevel.Ok, quality.Level);
        Assert.Contains("unknown addresses", Assert.Single(quality.Issues, i => i.Kind == QualityIssueKind.NamesMissing).Message);

        var marker = new SampleSet { PeriodNanos = 1_000_000, Records = 1 };
        marker.Add(1, [SampleSet.KernelFrame]);
        Assert.Null(Converted((marker, null)).UnnamedRatio);
    }

    [Fact]
    public void LossIsUnknownWithoutTheEndOfTheTrace()
    {
        Assert.Equal(0, new EventPipeLoss(100, 0, 0, Complete: true).Ratio);
        Assert.Null(new EventPipeLoss(100, 0, 0, Complete: false).Ratio);
        Assert.Equal(0.2, new EventPipeLoss(80, 20, 0, Complete: false).Ratio);
    }

    [Fact]
    public void HandBuiltProfileHasNoQuality() => Assert.Null(new Proto.ProfileBuilder().Quality);
}

/// <summary>What the header of the HTTP endpoints says.</summary>
public sealed class QualityHeaderTests
{
    // An "ok" names what it does not cover.
    [Fact]
    public void HeaderNamesTheNotesOfAnOkProfile()
    {
        var q = new RecordingQuality(ProfileSource.Runtime);
        q.Add(new QualityIssue(QualityIssueKind.RuntimeSampler, "limit", degrades: false));
        Assert.Equal("ok; notes=RuntimeSampler; source=runtime", PprofEndpoints.QualityHeaderValue(q));
        q.Add(new QualityIssue(QualityIssueKind.RuntimeSampler, "more", degrades: true));
        Assert.Equal("degraded; issues=RuntimeSampler; source=runtime", PprofEndpoints.QualityHeaderValue(q));
    }
}
