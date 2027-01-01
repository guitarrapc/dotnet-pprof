using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotNetPprof.Tests;

/// <summary>The jitdump that a recording asks the runtime for does not outlive a start that failed half way.</summary>
[Collection(nameof(LifecycleState))]
public sealed class JitDumpCleanupTests
{
    private const byte ProcessCommands = 4, EnablePerfMap = 5, DisablePerfMap = 6;

    private static void SkipUnlessOurs()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "the runtime writes a jitdump on Linux and macOS");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("DOTNET_PerfMapEnabled") is { Length: > 0 } v && v != "0", "the app turned the jitdump on itself");
    }

    [Fact]
    public void A_lost_answer_to_the_start_of_the_jitdump_leaves_no_file()
    {
        SkipUnlessOurs();
        // The command reaches the runtime, which turns the jitdump on; its answer is lost (as at a timeout).
        RuntimeClient.SentHook = (set, command) =>
        {
            if (set == ProcessCommands && command == EnablePerfMap) throw new IOException("answer lost (test)");
        };
        try
        {
            var e = Assert.Throws<ProfilerUnavailableException>(ClrCodeMap.Acquire);
            Assert.IsType<RuntimeAnswerLostException>(e.InnerException);
        }
        finally { RuntimeClient.SentHook = null; }
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath), "the jitdump of the failed start is still there");

        // The next recording gets its names, and cleans up as always.
        ClrCodeMap.Acquire();
        Assert.True(File.Exists(ClrCodeMap.JitDumpPath));
        ClrCodeMap.Release();
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath));
    }

    [Fact]
    public void A_jitdump_that_may_still_be_written_is_not_deleted()
    {
        SkipUnlessOurs();
        ClrCodeMap.Acquire();
        // The runtime does not answer the stop in time: it may go on writing, and a deleted file would grow unseen.
        RuntimeClient.SentHook = (set, command) =>
        {
            if (set == ProcessCommands && command == DisablePerfMap) throw new TimeoutIOException();
        };
        try { ClrCodeMap.Release(); }
        finally { RuntimeClient.SentHook = null; }
        Assert.True(File.Exists(ClrCodeMap.JitDumpPath));

        ClrCodeMap.Acquire();
        ClrCodeMap.Release();
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath));
    }

    [Fact]
    public void A_port_that_cannot_be_reached_is_not_a_lost_answer()
    {
        Assert.False(typeof(RuntimeAnswerLostException).IsAssignableFrom(typeof(ServerNotAvailableException)));
        Assert.True(new RuntimeAnswerLostException("x", new IOException(), timedOut: false) is ServerNotAvailableException);
    }
}
