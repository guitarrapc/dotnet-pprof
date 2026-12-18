using DotNetPprof.Proto;

namespace DotNetPprof;

/// <summary>Records one profile kind of the current process for a fixed duration (used by the HTTP endpoints).</summary>
public static class PprofCollector
{
    public static async Task<ProfileBuilder> CollectAsync(ProfileKind kind, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var recording = ProfileRecording.Start([kind]);
        try
        {
            await Task.Delay(duration, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The caller went away: stop the session so the next request can start, then rethrow.
            await recording.StopAsync();
            throw;
        }
        var profiles = await recording.StopAsync();
        return profiles[kind];
    }
}
