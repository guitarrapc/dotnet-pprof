using System.Diagnostics.CodeAnalysis;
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
                new DiagnosticsClient(Environment.ProcessId).EnablePerfMap(PerfMapType.JitDump);
            }
            catch (Exception e)
            {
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
            try { new DiagnosticsClient(Environment.ProcessId).DisablePerfMap(); }
            // At process exit the runtime has closed its diagnostics port: the file is still ours to delete.
            catch (ServerNotAvailableException) { }
            // Still on: the runtime goes on writing the file, and the next recording needs it.
            catch (Exception) { return; }
            try { File.Delete(JitDumpPath); }
            catch (Exception) { }
        }
    }
}
