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

    // The runtime ends the process when the running handler returns.
    private static volatile bool s_ending;

    /// <summary>Registers the handlers, once per process. Never throws.</summary>
    public static void Watch()
    {
        lock (Registrations)
        {
            if (Registrations.Count > 0) return;
            foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM })
            {
                PosixSignalRegistration registration;
                var last = false;
                try { registration = PosixSignalRegistration.Create(signal, context => OnSignal(context, last)); }
                catch (Exception) { continue; } // a platform without it: the signal ends the process without the files
                Registrations.Add(registration);
                last = CallLast(registration);
            }
            // The app runs on while the files are written, and one that saw the signal may return from Main before the
            // signal ends the process: the exit code would say success. The exit waits for the signal then.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (s_ending) Thread.Sleep(TimeSpan.FromSeconds(5)); };
        }
    }

    private static void OnSignal(PosixSignalContext context, bool last)
    {
        // Cancelled: the app handles the signal itself (a graceful shutdown), and Dispose or ProcessExit writes the files.
        if (context.Cancel || Pprof.Current is not { } session) return;
        if (last) s_ending = true; // no other handler can cancel it any more
        session.OnSignal(context.Signal);
    }

    /// <summary>
    /// Makes the runtime call this handler after every other one. It calls the last registered first, so the app's
    /// handlers from before the start would come after this one: they would wait for the files, and whether they cancel
    /// the signal (a graceful shutdown) would not be known yet. .NET has no API for the order, so this moves the handler
    /// in the runtime's own list. Where the list is not as expected (another runtime version), the order stays: the files
    /// are written before those handlers run. smoke.sh checks that it works.
    /// </summary>
    /// <returns>True when this handler is the last.</returns>
    private static bool CallLast(PosixSignalRegistration registration)
    {
        try
        {
            var token = typeof(PosixSignalRegistration).GetField("_token", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(registration);
            var registrations = typeof(PosixSignalRegistration).GetField("s_registrations", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
            if (token is null || registrations is not IDictionary bySignal) return false;
            lock (registrations) // the runtime's own lock for it
            {
                foreach (var value in bySignal.Values)
                {
                    if (value is not IList handlers || handlers.IndexOf(token) is var i && i < 0) continue;
                    if (i > 0)
                    {
                        handlers.RemoveAt(i);
                        handlers.Insert(0, token);
                    }
                    return true;
                }
            }
        }
        catch (Exception) { /* the order stays */ }
        return false;
    }
}
