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

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only called under JIT.")]
    public static void Acquire()
    {
        lock (Lock)
        {
            if (s_users++ > 0 || SetByApp) return;
            try
            {
                new DiagnosticsClient(Environment.ProcessId).EnablePerfMap(PerfMapType.JitDump);
                s_enabledByUs = true;
            }
            catch (Exception)
            {
                // No names for managed code then ([memfd:doublemapper], [System.Private.CoreLib.dll]); the values stay right.
            }
        }
    }

    public static void Release()
    {
        lock (Lock)
        {
            if (--s_users > 0 || !s_enabledByUs) return;
            s_enabledByUs = false;
            try
            {
                new DiagnosticsClient(Environment.ProcessId).DisablePerfMap();
                File.Delete(JitDumpPath);
            }
            catch (Exception) { }
        }
    }
}
