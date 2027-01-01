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
    private static bool s_enabledByUs;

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
                RuntimeClient.EnableJitDump();
            }
            catch (Exception e)
            {
                // The runtime may have turned the jitdump on all the same, and would write it for the rest of the process.
                if (e is RuntimeAnswerLostException) TurnOffAndDelete();
                throw new ProfilerUnavailableException(
                    "the OS sampler cannot name .NET methods under JIT: the runtime's diagnostics port did not answer " +
                    $"({e.GetType().Name}: {e.Message}), so it cannot be asked for a jitdump. Turn the port on (DOTNET_EnableDiagnostics " +
                    "not 0, a writable temp directory), or start the app with DOTNET_PerfMapEnabled=1 so that the runtime writes the " +
                    "names itself.", e);
            }
            s_enabledByUs = true;
            s_users++;
        }
    }

    public static void Release()
    {
        lock (Lock)
        {
            if (--s_users > 0 || !s_enabledByUs) return;
            s_enabledByUs = false;
            TurnOffAndDelete();
        }
    }

    /// <summary>
    /// Turns the jitdump off and deletes it. Only where dotnet-pprof turned it on, or may have: never what the app set.
    /// The file is deleted only when the runtime surely writes it no more: it said that it stopped, or its diagnostics
    /// port is gone, which is the end of the process. In every other case the file stays, because the runtime may
    /// still be writing it: a deleted one would go on growing unseen, and the next recording could not open it by
    /// its path. That recording turns it off and deletes it.
    /// </summary>
    private static void TurnOffAndDelete()
    {
        try { RuntimeClient.DisableJitDump(); }
        // At process exit the runtime has closed its diagnostics port: the file is still ours to delete.
        catch (RuntimePortGoneException) { }
        // The stop was not sent (no free file descriptor, ...), got no answer, or was refused.
        catch (Exception) { return; }
        try { File.Delete(JitDumpPath); }
        catch (Exception) { }
    }
}
