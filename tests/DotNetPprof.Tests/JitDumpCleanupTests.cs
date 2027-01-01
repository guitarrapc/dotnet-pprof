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
        ClrCodeMap.ProcessEndsForTests = false;
        ShowThePort();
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

    private string? _port;

    /// <summary>
    /// Takes the socket of the runtime's diagnostics port out of the temp directory, as a cleaner of temporary files
    /// does: the port cannot be found, and the runtime runs on and writes its jitdump.
    /// </summary>
    private void HideThePort()
    {
        _port = new DirectoryInfo(Path.GetTempPath()).GetFiles($"dotnet-diagnostic-{Environment.ProcessId}-*-socket")
            .MaxBy(f => f.LastWriteTimeUtc)!.FullName; // the newest, as RuntimeClient takes it
        File.Move(_port, _port + ".hidden");
    }

    private void ShowThePort()
    {
        if (_port is null) return;
        File.Move(_port + ".hidden", _port);
        _port = null;
    }

    /// <summary>The runtime has the start command, and writes the file when it comes to it: until then there is none.</summary>
    private static void WaitForTheJitDump()
    {
        for (var i = 0; i < 500 && !File.Exists(ClrCodeMap.JitDumpPath); i++) Thread.Sleep(10);
        Assert.True(File.Exists(ClrCodeMap.JitDumpPath), "the runtime did not start the jitdump");
    }

    private static void TheNextRecordingCleansUp(bool kept = true)
    {
        // A file that was kept is deleted at the end of the process at the latest; with none, no handler waits for it.
        Assert.Equal(kept, ClrCodeMap.WatchesTheEnd);
        ClrCodeMap.Acquire();
        Assert.True(File.Exists(ClrCodeMap.JitDumpPath));
        ClrCodeMap.Release();
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath), "the next recording left the jitdump");
        Assert.False(ClrCodeMap.WatchesTheEnd); // nothing is left to do then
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
        TheNextRecordingCleansUp(kept: false);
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
        // A start that did not reach the runtime leaves nothing behind, no handler either.
        Assert.Throws<ProfilerUnavailableException>(ClrCodeMap.Acquire);
        Assert.False(ClrCodeMap.WatchesTheEnd);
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

    [Fact]
    public void A_port_that_is_not_found_leaves_the_jitdump_of_a_recording()
    {
        ClrCodeMap.Acquire();
        HideThePort();
        Assert.Throws<ServerNotAvailableException>(RuntimeClient.DisableJitDump);
        ClrCodeMap.Release();
        ShowThePort();
        // The process runs on, and so does the jitdump: nothing was told to stop.
        Assert.True(File.Exists(ClrCodeMap.JitDumpPath));
        TheNextRecordingCleansUp();
    }

    [Fact]
    public void A_port_that_is_not_found_leaves_the_jitdump_of_a_failed_start()
    {
        RuntimeClient.SentHook = (set, command) =>
        {
            if (set != ProcessCommands || command != EnablePerfMap) return;
            HideThePort();
            throw new IOException("answer lost (test)");
        };
        Assert.Throws<ProfilerUnavailableException>(ClrCodeMap.Acquire);
        RuntimeClient.SentHook = null;
        ShowThePort();
        WaitForTheJitDump();
        TheNextRecordingCleansUp();
    }

    [Fact]
    public void At_the_end_of_the_process_the_jitdump_is_deleted_without_an_answer()
    {
        ClrCodeMap.Acquire();
        // What ProcessExit finds: the runtime has closed its port, and the process ends whatever the file is.
        HideThePort();
        ClrCodeMap.ProcessEndsForTests = true;
        ClrCodeMap.Release();
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath));
        // The test process goes on: the runtime still writes the deleted file, until it is told to stop.
        ClrCodeMap.ProcessEndsForTests = false;
        ShowThePort();
        RuntimeClient.DisableJitDump();
    }

    [Fact]
    public void A_jitdump_that_was_kept_is_read_whole_by_the_next_recording()
    {
        BeforeMarker(1); // compiled before the jitdump starts: among the methods the runtime writes at each start
        ClrCodeMap.Acquire();
        RuntimeClient.OpenHook = () => throw new SocketException((int)SocketError.TooManyOpenSockets);
        ClrCodeMap.Release();
        RuntimeClient.OpenHook = null;
        // The runtime is asked again while it still writes: it writes every method once more into the same file.
        ClrCodeMap.Acquire();
        try
        {
            KeptMarker(1);
            var entries = DotNetPprof.Native.Symbols.JitDump.Read(ClrCodeMap.JitDumpPath);
            var names = Enumerable.Range(0, entries.Count).Select(entries.Name).ToList();
            Assert.Contains(names, n => n.Contains(nameof(KeptMarker), StringComparison.Ordinal)); // jitted after the second start
            Assert.Contains(names, n => n.Contains(nameof(BeforeMarker), StringComparison.Ordinal)); // and one from before the first
        }
        finally { ClrCodeMap.Release(); }
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int KeptMarker(int x) => x + 1;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int BeforeMarker(int x) => x + 2;

    [Fact]
    public void A_session_whose_start_lost_its_answer_does_not_stay_in_the_runtime()
    {
        // The runtime holds at most 64 sessions. One whose connection was closed must not count for ever.
        const byte EventPipeCommands = 2, CollectTracing2 = 3;
        RuntimeClient.SentHook = (set, command) =>
        {
            if (set == EventPipeCommands && command == CollectTracing2) throw new IOException("answer lost (test)");
        };
        var providers = new[] { new EventPipeProvider("Microsoft-Windows-DotNETRuntime", System.Diagnostics.Tracing.EventLevel.Informational, 1) };
        for (var i = 0; i < 80; i++)
            Assert.Throws<RuntimeAnswerLostException>(() => RuntimeClient.StartSession(Environment.ProcessId, providers, false, 16));
        RuntimeClient.SentHook = null;
        Exception? last = null;
        for (var i = 0; i < 100; i++) // the runtime ends such a session when it next writes to it
        {
            try
            {
                using var session = RuntimeClient.StartSession(Environment.ProcessId, providers, false, 16);
                // The runtime answers a stop once the events are read to their end.
                var reader = Task.Run(() => session.EventStream.CopyTo(Stream.Null));
                session.Stop();
                Assert.True(reader.Wait(TimeSpan.FromSeconds(10)));
                return;
            }
            catch (ServerErrorException e) { last = e; Thread.Sleep(100); }
        }
        Assert.Fail($"no session could be started in 10 s after 80 lost starts: {last?.Message}");
    }
}
