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

    private readonly string? _pathBefore = Environment.GetEnvironmentVariable(PathVariable);

    public void Dispose()
    {
        RuntimeClient.SentHook = null;
        RuntimeClient.OpenHook = null;
        ShowThePort();
        // Whatever a test left half way (it failed): the next one starts as in a new process.
        var left = ClrCodeMap.JitDumpPath;
        try { RuntimeClient.DisableJitDump(); } catch (Exception) { }
        try { File.Delete(left); } catch (IOException) { } // its directory may be gone already
        ClrCodeMap.ResetForTests();
        Environment.SetEnvironmentVariable(PathVariable, _pathBefore);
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
    public void A_jitdump_that_the_runtime_still_writes_is_read_whole_by_the_next_recording()
    {
        BeforeMarker(1); // compiled before the jitdump starts: among the methods the runtime writes at each start
        ClrCodeMap.Acquire();
        // Neither this stop nor the one the next recording tries first can be sent: the runtime writes on.
        var opens = 0;
        RuntimeClient.OpenHook = () =>
        {
            if (++opens <= 2) throw new SocketException((int)SocketError.TooManyOpenSockets);
        };
        ClrCodeMap.Release();
        // Asked to start while it still writes, the runtime writes every method once more into the same file.
        ClrCodeMap.Acquire();
        Assert.Equal(3, opens);
        RuntimeClient.OpenHook = null;
        try
        {
            KeptMarker(1);
            var names = NamesInTheJitDump();
            Assert.Contains(names, n => n.Contains(nameof(KeptMarker), StringComparison.Ordinal)); // jitted after the second start
            Assert.Contains(names, n => n.Contains(nameof(BeforeMarker), StringComparison.Ordinal)); // and one from before the first
        }
        finally { ClrCodeMap.Release(); }
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath));
    }

    private static List<string> NamesInTheJitDump()
    {
        var entries = DotNetPprof.Native.Symbols.JitDump.Read(ClrCodeMap.JitDumpPath);
        return [.. Enumerable.Range(0, entries.Count).Select(entries.Name)];
    }

    // ---- The stop was carried out and only its answer was lost: the runtime writes no more ----

    private const string PathVariable = "DOTNET_PerfMapJitDumpPath";

    /// <summary>A recording whose stop the runtime carried out, and whose answer was lost; then the app moves the jitdumps to "b".</summary>
    private (string A, string B, string? Before) StopWithALostAnswerThenMove()
    {
        var before = Environment.GetEnvironmentVariable(PathVariable);
        var root = Directory.CreateTempSubdirectory("dotnet-pprof-moved-").FullName;
        var (a, b) = (Path.Combine(root, "a"), Path.Combine(root, "b"));
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        Environment.SetEnvironmentVariable(PathVariable, a);
        ClrCodeMap.Acquire();
        Assert.Equal(Path.Combine(a, $"jit-{Environment.ProcessId}.dump"), ClrCodeMap.JitDumpPath);
        LoseTheAnswerOf(DisablePerfMap, () => new TimeoutIOException());
        ClrCodeMap.Release();
        Assert.Single(Directory.GetFiles(a)); // kept: not known here that the runtime stopped
        Environment.SetEnvironmentVariable(PathVariable, b);
        return (a, b, before);
    }

    [Fact]
    public void After_a_stop_whose_answer_was_lost_the_next_recording_reads_the_file_the_runtime_writes_now()
    {
        var (a, b, before) = StopWithALostAnswerThenMove();
        try
        {
            RuntimeClient.SentHook = null;
            // Asked once more, the runtime says that it stopped: the old file goes, and the new one is where the runtime starts it.
            ClrCodeMap.Acquire();
            try
            {
                Assert.Equal(Path.Combine(b, $"jit-{Environment.ProcessId}.dump"), ClrCodeMap.JitDumpPath);
                Assert.Empty(Directory.GetFiles(a));
                MovedMarker(1);
                Assert.Contains(NamesInTheJitDump(), n => n.Contains(nameof(MovedMarker), StringComparison.Ordinal));
            }
            finally { ClrCodeMap.Release(); }
            Assert.Empty(Directory.GetFiles(a));
            Assert.Empty(Directory.GetFiles(b));
            Assert.False(ClrCodeMap.WatchesTheEnd);
        }
        finally
        {
            Environment.SetEnvironmentVariable(PathVariable, before);
            try { Directory.Delete(Path.GetDirectoryName(a)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void A_recording_does_not_start_while_it_cannot_be_told_which_jitdump_the_runtime_writes()
    {
        var (a, b, before) = StopWithALostAnswerThenMove();
        try
        {
            // The stop still gets no answer, and the jitdumps have moved: the runtime may write the old file, or would
            // start a new one. The recording is refused, and the runtime is not asked to start.
            _sent.Clear();
            var e = Assert.Throws<ProfilerUnavailableException>(ClrCodeMap.Acquire);
            Assert.Contains(PathVariable, e.Message);
            Assert.Equal([DisablePerfMap], _sent);
            Assert.Single(Directory.GetFiles(a));
            Assert.Empty(Directory.GetFiles(b));

            // Once the runtime answers, the recording starts, with the new file.
            RuntimeClient.SentHook = null;
            ClrCodeMap.Acquire();
            Assert.Equal(Path.Combine(b, $"jit-{Environment.ProcessId}.dump"), ClrCodeMap.JitDumpPath);
            ClrCodeMap.Release();
            Assert.Empty(Directory.GetFiles(a));
            Assert.Empty(Directory.GetFiles(b));
        }
        finally
        {
            Environment.SetEnvironmentVariable(PathVariable, before);
            try { Directory.Delete(Path.GetDirectoryName(a)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void With_the_path_unchanged_a_recording_starts_whether_the_runtime_had_stopped_or_not()
    {
        // The runtime stopped, and says nothing: neither to this stop nor to the one the next recording tries first.
        ClrCodeMap.Acquire();
        LoseTheAnswerOf(DisablePerfMap, () => new TimeoutIOException());
        ClrCodeMap.Release();
        ClrCodeMap.Acquire(); // the runtime starts a new file, at the same path
        RuntimeClient.SentHook = null;
        try
        {
            Assert.Equal([DisablePerfMap, DisablePerfMap, EnablePerfMap], _sent);
            // A method of this test alone: compiled only now, so it is in the file only if the runtime writes it now.
            SamePathMarker(1);
            Assert.Contains(NamesInTheJitDump(), n => n.Contains(nameof(SamePathMarker), StringComparison.Ordinal));
        }
        finally { ClrCodeMap.Release(); }
        Assert.False(File.Exists(ClrCodeMap.JitDumpPath));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int MovedMarker(int x) => x + 3;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int SamePathMarker(int x) => x + 4;

    [Fact]
    public void A_path_that_cannot_be_resolved_after_the_stop_was_confirmed_leaves_nothing_behind()
    {
        ClrCodeMap.Acquire();
        var kept = ClrCodeMap.JitDumpPath;
        RuntimeClient.OpenHook = () => throw new SocketException((int)SocketError.TooManyOpenSockets);
        ClrCodeMap.Release();
        RuntimeClient.OpenHook = null;
        Assert.True(File.Exists(kept));
        Assert.True(ClrCodeMap.WatchesTheEnd);

        // The variable names a directory relative to the current one, which is gone.
        var here = Directory.GetCurrentDirectory();
        var gone = Directory.CreateTempSubdirectory("dotnet-pprof-gone-").FullName;
        try
        {
            Directory.SetCurrentDirectory(gone);
            Directory.Delete(gone);
            Environment.SetEnvironmentVariable(PathVariable, ".");
            LoseTheAnswerOf(0, () => new IOException()); // loses none: only notes what is sent
            // The stop is asked again and answered; then the new path cannot be had, and the runtime is not asked to start.
            var e = Assert.Throws<ProfilerUnavailableException>(ClrCodeMap.Acquire);
            Assert.Contains(PathVariable, e.Message);
            Assert.Equal([DisablePerfMap], _sent);
        }
        finally
        {
            Directory.SetCurrentDirectory(here);
            Environment.SetEnvironmentVariable(PathVariable, _pathBefore);
            RuntimeClient.SentHook = null;
        }
        Assert.False(File.Exists(kept));
        Assert.False(ClrCodeMap.WatchesTheEnd);
        TheNextRecordingCleansUp(kept: false);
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
