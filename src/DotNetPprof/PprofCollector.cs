using DotNetPprof.Proto;

namespace DotNetPprof;

/// <summary>Records one profile kind of the current process for a fixed duration (used by the HTTP endpoints).</summary>
public static class PprofCollector
{
    public static Task<ProfileBuilder> CollectAsync(ProfileKind kind, TimeSpan duration, CancellationToken cancellationToken = default)
        => CollectAsync(kind, duration, started: null, cancellationToken);

    /// <summary>
    /// Same as <see cref="CollectAsync(ProfileKind, TimeSpan, CancellationToken)"/>, and calls <paramref name="started"/>
    /// once the recording runs. The HTTP endpoints use it to send the response headers early, so that the stop and
    /// the conversion do not count against the client's header timeout (go tool pprof waits 1.5 x seconds + 5 s).
    /// </summary>
    public static async Task<ProfileBuilder> CollectAsync(ProfileKind kind, TimeSpan duration, Func<Task>? started, CancellationToken cancellationToken = default)
    {
        var recording = ProfileRecording.Start([kind]);
        try
        {
            if (started is not null) await started().ConfigureAwait(false);
            await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The caller went away (or could not be answered): stop the session so the next request can start, then rethrow.
            try { await recording.StopAsync().ConfigureAwait(false); } catch { /* the original error matters more */ }
            throw;
        }
        var profiles = await recording.StopAsync().ConfigureAwait(false);
        return profiles[kind];
    }
}
