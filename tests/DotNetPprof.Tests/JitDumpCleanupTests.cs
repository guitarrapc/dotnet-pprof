using System.Net.Sockets;
using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotNetPprof.Tests;

/// <summary>
/// The jitdump that a recording asks the runtime for does not outlive a start that failed half way, and is never
/// deleted while the runtime may still be writing it. The commands go to the real runtime of the test process.
/// </summary>
[Collection(nameof(LifecycleState))]
public sealed class JitDumpCleanupTests : IDisposable
{
    private const byte ProcessCommands = 4, EnablePerfMap = 5, DisablePerfMap = 6;
    private readonly List<byte> _sent = [];

    public JitDumpCleanupTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "the runtime writes a jitdump on Linux and macOS");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("DOTNET_PerfMapEnabled") is { Length: > 0 } v && v != "0", "the app turned the jitdump on itself");
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath), "a jitdump of an earlier test is left");
    }

    public void Dispose()
    {
        RuntimeClient.SentHook = null;
        RuntimeClient.OpenHook = null;
        if (!File.Exists(ClrCodeMap.JitDumpPath)) return;
        // A test failed half way: leave nothing to the next one.
        try { RuntimeClient.DisableJitDump(); } catch (Exception) { }
        File.Delete(ClrCodeMap.JitDumpPath);
    }

    /// <summary>The command reaches the runtime, which carries it out; its answer is lost, as at a timeout.</summary>
    private void LoseTheAnswerOf(byte lost, Func<Exception> error) => RuntimeClient.SentHook = (set, command) =>
    {
        if (set != ProcessCommands) return;
        lock (_sent) _sent.Add(command);
        if (command == lost) throw error();
    };

    /// <summary>The runtime has the start command, and writes the file when it comes to it: until then there is none.</summary>
    private static void WaitForTheJitDump()
    {
        for (var i = 0; i < 500 && !File.Exists(ClrCodeMap.JitDumpPath); i++) Thread.Sleep(10);
        Assert.True(File.Exists(ClrCodeMap.JitDumpPath), "the runtime did not start the jitdump");
    }

    private static void TheNextRecordingCleansUp()
    {
        ClrCodeMap.Acquire();
        Assert.True(File.Exists(ClrCodeMap.JitDumpPath));
        ClrCodeMap.Release();
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath), "the next recording left the jitdump");
    }

    [Fact]
    public void A_lost_answer_to_the_start_turns_the_jitdump_off_and_deletes_it()
    {
        LoseTheAnswerOf(EnablePerfMap, () => new IOException("answer lost (test)"));
        var e = Assert.Throws<ProfilerUnavailableException>(ClrCodeMap.Acquire);
        Assert.IsType<RuntimeAnswerLostException>(e.InnerException);
        // The stop was sent and answered. The runtime takes one command at a time, so it had started the jitdump before
        // it answered the stop: the file was there, and no later one can come.
        Assert.Equal([EnablePerfMap, DisablePerfMap], _sent);
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath), "the jitdump of the failed start is still there");
        RuntimeClient.SentHook = null;
        TheNextRecordingCleansUp();
    }

    [Fact]
    public void A_stop_that_could_not_be_sent_leaves_the_jitdump_of_a_failed_start()
    {
        LoseTheAnswerOf(EnablePerfMap, () => new IOException("answer lost (test)"));
        // After the start: no connection can be made, as without a free file descriptor. The port itself is there.
        var opens = 0;
        RuntimeClient.OpenHook = () =>
        {
            if (++opens > 1) throw new SocketException((int)SocketError.TooManyOpenSockets);
        };
        Assert.Throws<ProfilerUnavailableException>(ClrCodeMap.Acquire);
        Assert.Equal(2, opens);
        Assert.Equal([EnablePerfMap], _sent);
        RuntimeClient.OpenHook = null;
        RuntimeClient.SentHook = null;
        // The runtime writes the file, and nobody told it to stop: it must not be deleted under it.
        WaitForTheJitDump();
        TheNextRecordingCleansUp();
    }

    [Fact]
    public void A_stop_that_could_not_be_sent_leaves_the_jitdump_of_a_recording()
    {
        ClrCodeMap.Acquire();
        RuntimeClient.OpenHook = () => throw new SocketException((int)SocketError.TooManyOpenSockets);
        ClrCodeMap.Release();
        RuntimeClient.OpenHook = null;
        Assert.True(File.Exists(ClrCodeMap.JitDumpPath));
        TheNextRecordingCleansUp();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_stop_without_an_answer_leaves_the_jitdump(bool timeout)
    {
        ClrCodeMap.Acquire();
        LoseTheAnswerOf(DisablePerfMap, () => timeout ? new TimeoutIOException() : new EndOfStreamException());
        ClrCodeMap.Release();
        RuntimeClient.SentHook = null;
        Assert.True(File.Exists(ClrCodeMap.JitDumpPath));
        TheNextRecordingCleansUp();
    }

    [Fact]
    public void A_failure_before_the_command_is_sent_is_not_a_lost_answer_and_not_a_port_that_is_gone()
    {
        RuntimeClient.OpenHook = () => throw new SocketException((int)SocketError.TooManyOpenSockets);
        LoseTheAnswerOf(0, () => new IOException());
        // Exactly this type: neither of the two that say more.
        var e = Assert.Throws<ServerNotAvailableException>(RuntimeClient.EnableJitDump);
        Assert.IsType<SocketException>(e.InnerException);
        Assert.Empty(_sent);
        RuntimeClient.OpenHook = null;
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath));
    }

    [Fact]
    public void A_failure_after_the_command_is_sent_is_a_lost_answer()
    {
        LoseTheAnswerOf(DisablePerfMap, () => new TimeoutIOException());
        Assert.Throws<RuntimeAnswerLostException>(RuntimeClient.DisableJitDump); // off already: changes nothing
        Assert.Equal([DisablePerfMap], _sent);
    }
}
