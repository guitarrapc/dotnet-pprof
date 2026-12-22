using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DotNetPprof;

/// <summary>
/// Ctrl+C (SIGINT) and SIGTERM end the process without a ProcessExit (since .NET 10 SIGTERM too): the running session
/// writes its files before that. The signal is never cancelled here, so the process ends as it does without the
/// profiler, exit code included.
/// </summary>
internal static class TerminationSignals
{
    // Kept for the life of the process, not for a session: on Windows the OS holds a lock while a handler runs, and
    // removing the last handler needs that lock, so a stop that waited for it would never return.
    private static readonly List<PosixSignalRegistration> Registrations = [];

    /// <summary>Registers the handlers, once per process. Never throws.</summary>
    public static void Watch()
    {
        lock (Registrations)
        {
            if (Registrations.Count > 0) return;
            foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM })
            {
                PosixSignalRegistration registration;
                try { registration = PosixSignalRegistration.Create(signal, OnSignal); }
                catch (Exception) { continue; } // a platform without it: the signal ends the process without the files
                Registrations.Add(registration);
                CallLast(registration);
            }
        }
    }

    private static void OnSignal(PosixSignalContext context)
    {
        // Cancelled: the app handles the signal itself (a graceful shutdown), and Dispose or ProcessExit writes the files.
        if (!context.Cancel) Pprof.Current?.OnSignal(context.Signal);
    }

    /// <summary>
    /// Makes the runtime call this handler after every other one. It calls the last registered first, so the app's
    /// handlers from before the start would come after this one: they would wait for the files, and whether they cancel
    /// the signal (a graceful shutdown) would not be known yet. .NET has no API for the order, so this moves the handler
    /// in the runtime's own list. Where the list is not as expected (another runtime version), the order stays: the files
    /// are written before those handlers run. smoke.sh checks that it works.
    /// </summary>
    private static void CallLast(PosixSignalRegistration registration)
    {
        try
        {
            var token = typeof(PosixSignalRegistration).GetField("_token", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(registration);
            var registrations = typeof(PosixSignalRegistration).GetField("s_registrations", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
            if (token is null || registrations is not IDictionary bySignal) return;
            lock (registrations) // the runtime's own lock for it
            {
                foreach (var value in bySignal.Values)
                {
                    if (value is not IList handlers || handlers.IndexOf(token) is var i && i <= 0) continue;
                    handlers.RemoveAt(i);
                    handlers.Insert(0, token);
                }
            }
        }
        catch (Exception) { /* the order stays */ }
    }
}
