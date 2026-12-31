using Microsoft.Diagnostics.NETCore.Client;
using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using DotNetPprof.Native.Sampling.MacOS;
using DotNetPprof.Native.Sampling.Windows;

namespace DotNetPprof.Tests;

/// <summary>What an OS-sampled profile says when the runtime's trace, which has the lines and on Windows the names, is not whole.</summary>
[Collection(nameof(LifecycleState))]
public class MissingNamesTests
{
    private static async Task<RecordingQuality> Record(Exception failure)
    {
        Assert.SkipUnless(NativeRecording.CpuUnavailable is null, "no OS sampler");
        EventPipeRecording.StopHook = () => throw failure;
        try
        {
            ProfileRecording recording;
            try { recording = ProfileRecording.Start([ProfileKind.Cpu], cpuSampler: CpuSampler.Os); }
            catch (ProfilerUnavailableException e)
            {
                Assert.Skip(e.Message);
                throw;
            }
            for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.ElapsedMilliseconds < 300;) { }
            var profile = (await recording.StopAsync())[ProfileKind.Cpu];
            return profile.Quality!;
        }
        finally { EventPipeRecording.StopHook = null; }
    }

    [Fact]
    public async Task AProfileWhoseTraceCannotBeReadIsDegradedWhereItsNamesComeFromIt()
    {
        var quality = await Record(new IOException("(test)"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(quality.Issues, i => i.Kind == QualityIssueKind.NamesMissing && i.Degrades && i.Message.Contains("(test)"));
            Assert.Equal(QualityLevel.Degraded, quality.Level);
        }
        else Assert.Contains(quality.Issues, i => i.Kind == QualityIssueKind.SourceLinesMissing && !i.Degrades && i.Message.Contains("(test)"));
    }

    [Fact]
    public async Task AProfileWithoutTheRundownIsDegradedWhereItsNamesComeFromIt()
    {
        var quality = await Record(new ServerNotAvailableException("(test)"));
        Assert.Equal(OperatingSystem.IsWindows(), quality.Issues.Any(i => i.Kind == QualityIssueKind.NoRundown && i.Degrades));
        Assert.DoesNotContain(quality.Issues, i => i.Kind == QualityIssueKind.SourceLinesMissing); // what came before the end is read
        if (OperatingSystem.IsWindows()) Assert.Equal(QualityLevel.Degraded, quality.Level);
    }

    [Fact]
    public void MissingNamesDegradeAndMissingLinesDoNot()
    {
        var whole = new EventPipeLoss(100, 0, 0, Complete: true);
        Assert.Null(EventPipeRecording.Incomplete(noRundown: false, whole));
        // Which events were lost is not known: the unload event of a method whose memory another one has now can be among them.
        var perhaps = EventPipeRecording.Incomplete(noRundown: false, whole with { Lost = 5 });
        Assert.Equal((QualityIssueKind.NamesMissing, true), (perhaps!.Kind, perhaps.Degrades));
        var none = EventPipeRecording.Incomplete(noRundown: true, whole);
        Assert.Equal((QualityIssueKind.NoRundown, true), (none!.Kind, none.Degrades));
        Assert.Equal(QualityIssueKind.NoRundown, EventPipeRecording.Incomplete(noRundown: false, whole with { Complete = false })!.Kind);
        var some = EventPipeRecording.Incomplete(noRundown: false, whole with { LostRundown = 5 });
        Assert.Equal((QualityIssueKind.NamesMissing, true), (some!.Kind, some.Degrades));

        Assert.Null(ProfileRecording.MissingFromTrace(names: true, null, null));
        Assert.Null(ProfileRecording.MissingFromTrace(names: false, null, none)); // the names come from elsewhere
        Assert.Same(none, ProfileRecording.MissingFromTrace(names: true, null, none));
        Assert.True(ProfileRecording.MissingFromTrace(names: true, "why", null)!.Degrades);
        Assert.False(ProfileRecording.MissingFromTrace(names: false, "why", null)!.Degrades);
    }

    [Fact]
    public void ARefusedCpuProfileIsNotExplainedWithContextSwitches()
    {
        var set = new Native.Sampling.SampleSet { PeriodNanos = 1_000_000, Records = 90, Lost = 10 };
        var e = Assert.Throws<ProfileDataLostException>(() => NativeRecording.CheckLoss(ProfileKind.Cpu, set, "CPU samples"));
        foreach (var wrong in new[] { "kernel", "switch", "use the cpu profile" }) Assert.DoesNotContain(wrong, e.Message);
        Assert.Contains("10 of 100", e.Message);
        Assert.Contains("context switches", Assert.Throws<ProfileDataLostException>(() => NativeRecording.CheckLoss(ProfileKind.Block, set, "context switch records")).Message);
    }

    [Fact]
    public void WhatTheAppDoesAfterTheStopWasAskedForIsNotInTheProfile()
    {
        Assert.SkipUnless(NativeRecording.CpuUnavailable is null, "no OS sampler");
        NativeRecording? recording = null;
        try
        {
            recording = NativeRecording.Create(cpu: true);
            recording.StartCpu();
            static void Burn(int milliseconds) { for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.ElapsedMilliseconds < milliseconds;) { } }
            var id = ProfilerThreads.CurrentId();
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            recording.OpenWindow(start);
            Burn(200);
            var stop = System.Diagnostics.Stopwatch.GetTimestamp();
            recording.CloseWindow(stop);
            Burn(400); // the thread that stops is late
            recording.StopSampling(System.Diagnostics.Stopwatch.GetTimestamp()); // and the first end counts
            var time = recording.CpuSamples!.Stacks.Where(s => s.Tid == id).Sum(s => s.Value) / 1e6;
            Assert.InRange(time, 50, System.Diagnostics.Stopwatch.GetElapsedTime(start, stop).TotalMilliseconds + 3);
        }
        catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); }
        finally { recording?.Dispose(); } // also where it did not start: it has the runtime's code map
    }

    [Fact]
    public void WhatTheReaderDoesAcrossTheEndCountsUpToTheEnd()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        using ManualResetEventSlim opened = new(false), busy = new(false);
        void InTheKernel()
        {
            if (!opened.IsSet || busy.IsSet) return;
            busy.Set();
            Read(TimeSpan.FromMilliseconds(800));
        }
        using var source = new Native.Sampling.Linux.PerfEventSource(1_000_000, 16, InTheKernel, Native.Sampling.Linux.PerfMode.Cpu) { WaitForWindow = true };
        try { source.Start(); }
        catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); }
        source.OpenWindow(System.Diagnostics.Stopwatch.GetTimestamp());
        opened.Set();
        Assert.True(busy.Wait(10_000));
        Thread.Sleep(200);
        source.CloseWindow(System.Diagnostics.Stopwatch.GetTimestamp());
        source.Stop();
        Assert.InRange(source.SystemTime.Reader / 1e6, 20, 450); // 200 of the 800 ms, if it had a core all the time
    }

    private static void Read(TimeSpan time)
    {
        using var zero = File.OpenRead("/dev/zero");
        var buffer = new byte[1 << 20];
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.Elapsed < time;) zero.ReadExactly(buffer);
    }

    [Fact]
    public void AWindowThatOpensAndClosesWhileTheReaderSleepsHasNoTimeOfIt()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        // The reader sleeps for 10 ms at a time and scans every 100 ms: some of these are in the sleep right before a scan.
        for (var after = 86; after <= 104; after += 2)
        {
            long scanned = 0;
            var closed = false;
            void InTheKernel()
            {
                if (Volatile.Read(ref closed)) Read(TimeSpan.FromMilliseconds(50));
                Volatile.Write(ref scanned, System.Diagnostics.Stopwatch.GetTimestamp());
            }
            using var source = new Native.Sampling.Linux.PerfEventSource(1_000_000, 16, InTheKernel, Native.Sampling.Linux.PerfMode.Cpu) { WaitForWindow = true };
            try { source.Start(); }
            catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); }
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref scanned) != 0, 10_000));
            var last = Volatile.Read(ref scanned); // this one: the next scan can come before the time is over
            while (System.Diagnostics.Stopwatch.GetElapsedTime(last).TotalMilliseconds < after) Thread.Sleep(1);
            source.OpenWindow(System.Diagnostics.Stopwatch.GetTimestamp());
            source.CloseWindow(System.Diagnostics.Stopwatch.GetTimestamp());
            Volatile.Write(ref closed, true);
            Thread.Sleep(100); // the thread that stops is late
            source.Stop();
            Assert.InRange(source.SystemTime.Reader / 1e6, 0, 10);
        }
    }

    [Fact]
    public void WhatTheReaderDoesAfterTheEndIsNotTakenFromTheAppsKernelTime()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "perf_event is Linux only");
        var closed = false;
        // At every scan for threads after the end the reader is busy in the kernel.
        void InTheKernel()
        {
            if (!Volatile.Read(ref closed)) return;
            Read(TimeSpan.FromMilliseconds(300));
        }
        using var source = new Native.Sampling.Linux.PerfEventSource(1_000_000, 16, InTheKernel, Native.Sampling.Linux.PerfMode.Cpu) { WaitForWindow = true };
        try { source.Start(); }
        catch (ProfilerUnavailableException e) { Assert.Skip(e.Message); }
        source.OpenWindow(System.Diagnostics.Stopwatch.GetTimestamp());
        Thread.Sleep(200);
        source.CloseWindow(System.Diagnostics.Stopwatch.GetTimestamp());
        Volatile.Write(ref closed, true);
        Thread.Sleep(500); // the thread that stops is late
        source.Stop();
        Assert.InRange(source.SystemTime.Reader / 1e6, 0, 60); // it was in the kernel for some 300 ms after the end
    }

    [Fact]
    public void WindowsIsNotToldOfFilesThatItDoesNotRead()
    {
        Assert.DoesNotContain("/tmp", NativeProfileConverter.UnnamedReason(windows: true));
        Assert.DoesNotContain("install", NativeProfileConverter.UnnamedReason(windows: true));
        Assert.Contains("/tmp/perf-<pid>.map", NativeProfileConverter.UnnamedReason(windows: false));
    }

    [Fact]
    public void ASamplerThatDoesNotStartIsForgotten()
    {
        // Without its library, as in an app that was published without it.
        var watches = ProfilerThreads.WatchCount;
        if (!OperatingSystem.IsWindows())
            Assert.Throws<ProfilerUnavailableException>(() => NativeRecording.Start(new WindowsCpuSource(1_000_000)));
        if (!OperatingSystem.IsMacOS())
            Assert.Throws<ProfilerUnavailableException>(() => NativeRecording.Start(new MacCpuSource(1_000_000)));
        Assert.Equal(watches, ProfilerThreads.WatchCount);
    }
}
