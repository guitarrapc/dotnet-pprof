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
    private static bool s_processEnds;
    private static bool s_watchesTheEnd;

    /// <summary>The jitdump the runtime writes, where the runtime writes it.</summary>
    public static string JitDumpPath =>
        Path.Combine(Environment.GetEnvironmentVariable("DOTNET_PerfMapJitDumpPath") is { Length: > 0 } dir ? dir : "/tmp",
            $"jit-{Environment.ProcessId}.dump");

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
            try
            {
                WatchTheEnd();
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
            if (--s_users > 0 || !s_mayBeOn) return;
            TurnOffAndDelete();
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
        try { File.Delete(JitDumpPath); }
        catch (Exception) { }
    }

    /// <summary>
    /// ProcessExit is the one sure sign that the process ends; the runtime raises it after it has closed its diagnostics
    /// port. Registered before the first jitdump is asked for, and so before the handler of any session that uses it
    /// (handlers run in the order they were added): a recording that such a handler stops finds the sign set.
    /// </summary>
    private static void WatchTheEnd()
    {
        if (s_watchesTheEnd) return;
        s_watchesTheEnd = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            lock (Lock)
            {
                s_processEnds = true;
                // A jitdump that was kept because its stop had no known outcome, and that no recording reads now.
                if (s_mayBeOn && s_users == 0) TurnOffAndDelete();
            }
        };
    }

    /// <summary>Tests only: what the ProcessExit handler sets.</summary>
    internal static bool ProcessEndsForTests
    {
        set { lock (Lock) s_processEnds = value; }
    }
}
