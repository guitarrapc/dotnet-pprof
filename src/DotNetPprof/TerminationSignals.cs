using System.Runtime.InteropServices;

namespace DotNetPprof;

/// <summary>
/// Ctrl+C (SIGINT), SIGTERM and SIGHUP (the terminal is closed, the SSH connection is lost; on Windows the console window
/// is closed) end the process without a ProcessExit (since .NET 10 SIGTERM too): the running session writes its files
/// before that. The signal is never cancelled here, so the process ends as it does without the profiler, exit code
/// included. A SIGHUP that the process ignores (nohup) stays ignored: the runtime installs no handler for it.
/// </summary>
/// <remarks>
/// <para>
/// .NET calls the handlers of a signal one after another, the last registered first, and ends the process after them
/// unless one cancelled the signal. This handler keeps its place in that order. An app's handler registered after the
/// first Pprof.Start has run already, so its Cancel is seen and the recording goes on. One registered before it runs
/// later: nothing tells whether it will cancel, so the files are written first, and the recording ends at the signal.
/// </para>
/// <para>
/// The runtime gives the handlers of SIGINT and SIGTERM a thread of their own, but runs those of SIGHUP on the thread pool
/// (not on Windows). While all threads of the pool are blocked, a SIGHUP therefore neither writes the files nor ends the
/// process; SIGTERM still does both. .NET has no public API to change that.
/// </para>
/// </remarks>
internal static class TerminationSignals
{
    // Kept for the life of the process, not for a session: on Windows the OS holds a lock while a handler runs, and
    // removing the last handler needs that lock, so a stop that waited for it would never return.
    private static readonly List<PosixSignalRegistration> Registrations = [];

    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(250);
    private static int s_writing; // signals whose handler writes the files now
    private static long s_wrote = -(long)Grace.TotalMilliseconds; // when the last of them returned

    /// <summary>Registers the handlers, once per process. Never throws.</summary>
    public static void Watch()
    {
        lock (Registrations)
        {
            if (Registrations.Count > 0) return;
            foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGHUP })
            {
                try { Registrations.Add(PosixSignalRegistration.Create(signal, OnSignal)); }
                catch (Exception) { /* a platform without it: the signal ends the process without the files */ }
            }
            AppDomain.CurrentDomain.ProcessExit += (_, _) => LetSignalEnd();
        }
    }

    private static void OnSignal(PosixSignalContext context)
    {
        // Cancelled: the app handles the signal itself (a graceful shutdown), and Dispose or ProcessExit writes the files.
        if (context.Cancel || Pprof.Current is not { } session) return;
        Interlocked.Increment(ref s_writing);
        try { session.OnSignal(context.Signal); }
        finally
        {
            Volatile.Write(ref s_wrote, Environment.TickCount64);
            Interlocked.Decrement(ref s_writing);
        }
    }

    /// <summary>
    /// The app runs on while a signal has its files written, and one that saw the signal may return from Main in that
    /// time: the exit code would say success. The exit waits until the files are written, and a moment more: the runtime
    /// ends the process by the signal once the handlers returned.
    /// </summary>
    private static void LetSignalEnd()
    {
        while (Volatile.Read(ref s_writing) > 0 || Environment.TickCount64 - Volatile.Read(ref s_wrote) < Grace.TotalMilliseconds)
            Thread.Sleep(10);
    }
}
