using System.Diagnostics.CodeAnalysis;
using DotNetPprof.EventPipe;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotNetPprof.Native;

/// <summary>
/// Under JIT the OS sees managed code as anonymous memory (JIT code) or as bytes of a .dll mapping
/// (ReadyToRun code). While an OS-sampled recording runs, this asks the runtime, through the diagnostics
/// port, for a jitdump (<c>/tmp/jit-&lt;pid&gt;.dump</c>): every method compiled so far and every precompiled
/// method in use, then each new one. It is turned off and deleted at the end, unless the app had turned it
/// on itself (DOTNET_PerfMapEnabled).
/// </summary>
internal static class ClrCodeMap
{
    private static readonly object Lock = new();
    private static int s_users;
    // dotnet-pprof asked the runtime for the jitdump, and the runtime has not said since that it stopped: it may be
    // writing the file. Also after a start or a stop whose outcome is not known.
    private static bool s_mayBeOn;
    // Where the runtime writes that jitdump: fixed when it is asked for, and kept for as long as it may be on.
    // While s_mayBeOn without a recording, the runtime is in one of two states that cannot be told apart from here:
    // it writes the file at s_path, or it has stopped and closed it. Every step from there must be right for both.
    private static volatile string? s_path;
    private static bool s_processEnds;
    private static EventHandler? s_onProcessExit;

    /// <summary>
    /// The jitdump the runtime writes, where the runtime writes it. The runtime reads the directory from the
    /// environment when it is asked to start (measured: a variable that the app set later counts), so a jitdump that
    /// dotnet-pprof asked for keeps the path of that moment, whatever the variable says afterwards.
    /// </summary>
    public static string JitDumpPath => s_path ?? PathNow();

    private static string PathNow() =>
        Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("DOTNET_PerfMapJitDumpPath") is { Length: > 0 } dir ? dir : "/tmp",
            $"jit-{Environment.ProcessId}.dump"));

    private static bool SetByApp =>
        Environment.GetEnvironmentVariable("DOTNET_PerfMapEnabled") is { Length: > 0 } v && v != "0";

    /// <summary>
    /// Turns the jitdump on for a recording. Throws <see cref="ProfilerUnavailableException"/> when the runtime
    /// cannot be asked: without it no managed method would have a name ([memfd:doublemapper] only).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only called under JIT.")]
    public static void Acquire()
    {
        lock (Lock)
        {
            if (s_users > 0 || SetByApp)
            {
                s_users++;
                return;
            }
            if (s_mayBeOn)
            {
                // Left from a start or a stop whose outcome is not known: the runtime may still write the file at
                // s_path, or it stopped and only its answer was lost. It is asked to stop once more: an answer
                // confirms that the runtime no longer writes the file (not which of the two it was before).
                TurnOffAndDelete();
                Settle(); // with the answer nothing is left to watch, whatever fails below
            }
            string now;
            try { now = PathNow(); }
            catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                // A relative directory in the variable, and a current directory that is gone, for one.
                throw new ProfilerUnavailableException(
                    "the OS sampler cannot name .NET methods under JIT: the directory in DOTNET_PerfMapJitDumpPath, where the " +
                    $"runtime would write its jitdump, cannot be resolved ({e.GetType().Name}: {e.Message}).", e);
            }
            // Still not known. Asked to start, a runtime that writes goes on with its file at s_path, and one that had
            // stopped starts a new file where the variable points now. Only if that is the same path is it known which
            // file this recording has to read, and which one to delete after it.
            if (s_mayBeOn && now != s_path)
                throw new ProfilerUnavailableException(
                    "the OS sampler cannot name .NET methods under JIT: the runtime did not answer when an earlier recording " +
                    $"asked it to stop its jitdump {s_path}, and still does not, and DOTNET_PerfMapJitDumpPath has changed since. " +
                    "Whether the runtime writes that file or would start a new one cannot be told.");
            if (!s_mayBeOn) s_path = now;
            WatchTheEnd();
            try
            {
                RuntimeClient.EnableJitDump();
            }
            catch (Exception e)
            {
                // The runtime may have turned the jitdump on all the same, and would write it for the rest of the process.
                if (e is RuntimeAnswerLostException)
                {
                    s_mayBeOn = true;
                    TurnOffAndDelete();
                }
                Settle();
                throw new ProfilerUnavailableException(
                    "the OS sampler cannot name .NET methods under JIT: the runtime's diagnostics port did not answer " +
                    $"({e.GetType().Name}: {e.Message}), so it cannot be asked for a jitdump. Turn the port on (DOTNET_EnableDiagnostics " +
                    "not 0, a writable temp directory), or start the app with DOTNET_PerfMapEnabled=1 so that the runtime writes the " +
                    "names itself.", e);
            }
            s_mayBeOn = true;
            s_users++;
        }
    }

    public static void Release()
    {
        lock (Lock)
        {
            if (--s_users > 0) return;
            if (s_mayBeOn) TurnOffAndDelete();
            Settle();
        }
    }

    /// <summary>
    /// Turns the jitdump off and deletes it. Only where dotnet-pprof turned it on, or may have: never what the app set.
    /// The file is deleted only when the runtime surely writes it no more: it said that it stopped, or the process
    /// ends. In every other case (the stop could not be sent, got no answer, was refused) the file stays, because the
    /// runtime may still be writing it: a deleted one would go on growing unseen, and the next recording could not
    /// open it by its path. That recording, or the end of the process, turns it off and deletes it.
    /// That the diagnostics port cannot be found says nothing: its socket may have been removed from the temp
    /// directory, or the directory replaced, while the process runs on.
    /// </summary>
    private static void TurnOffAndDelete()
    {
        try { RuntimeClient.DisableJitDump(); }
        catch (Exception)
        {
            // At the end of the process the runtime has closed its diagnostics port: nothing can be asked any more.
            if (!s_processEnds) return;
        }
        s_mayBeOn = false;
        // The file that was asked for: not what the variable names by now.
        try { File.Delete(s_path!); }
        catch (Exception) { }
    }

    /// <summary>
    /// ProcessExit is the one sure sign that the process ends; the runtime raises it after it has closed its diagnostics
    /// port. Watched from before a jitdump is asked for, and so before the handler of the session that uses it is
    /// added (handlers run in the order they were added): a recording that such a handler stops finds the sign set.
    /// </summary>
    private static void WatchTheEnd()
    {
        if (s_onProcessExit is not null) return;
        s_onProcessExit = (_, _) =>
        {
            lock (Lock)
            {
                s_processEnds = true;
                // A jitdump that was kept because its stop had no known outcome, and that no recording reads now.
                if (s_mayBeOn && s_users == 0) TurnOffAndDelete();
                Settle();
            }
        };
        AppDomain.CurrentDomain.ProcessExit += s_onProcessExit;
    }

    /// <summary>
    /// With no recording and no jitdump that may be on, nothing is left to do at the end of the process: the handler
    /// goes. A handler that stayed would hold this assembly, which an app may have loaded to unload it again.
    /// </summary>
    private static void Settle()
    {
        if (s_users > 0 || s_mayBeOn) return;
        s_path = null;
        if (s_onProcessExit is null) return;
        AppDomain.CurrentDomain.ProcessExit -= s_onProcessExit;
        s_onProcessExit = null;
    }

    /// <summary>Tests only: what the ProcessExit handler sets.</summary>
    internal static bool ProcessEndsForTests
    {
        set { lock (Lock) s_processEnds = value; }
    }

    /// <summary>Tests only: forgets everything, as in a new process. The caller has stopped and deleted the jitdump.</summary>
    internal static void ResetForTests()
    {
        lock (Lock)
        {
            (s_users, s_mayBeOn, s_processEnds) = (0, false, false);
            Settle();
        }
    }

    /// <summary>Tests only: whether the end of the process is watched.</summary>
    internal static bool WatchesTheEnd
    {
        get { lock (Lock) return s_onProcessExit is not null; }
    }
}
