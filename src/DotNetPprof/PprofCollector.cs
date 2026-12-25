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
    public static Task<ProfileBuilder> CollectAsync(ProfileKind kind, TimeSpan duration, Func<Task>? started, CancellationToken cancellationToken = default)
        => CollectAsync(kind, duration, CpuSampler.Auto, started, cancellationToken);

    /// <summary>The same, with the choice of who takes the samples of a cpu profile (<see cref="CpuSampler.Os"/> turns the Windows sampler on).</summary>
    public static async Task<ProfileBuilder> CollectAsync(ProfileKind kind, TimeSpan duration, CpuSampler cpuSampler, Func<Task>? started, CancellationToken cancellationToken = default)
    {
        // A request that is already cancelled (the client went away) starts nothing.
        cancellationToken.ThrowIfCancellationRequested();
        var recording = ProfileRecording.Start([kind], cpuSampler: cpuSampler);
        try
        {
            if (started is not null) await started().ConfigureAwait(false);
            await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The caller went away (or could not be answered): nobody reads a profile now, so the recording is
            // discarded without making one: no full GC for the heap profile, no conversion. The next request can start.
            await recording.AbortAsync().ConfigureAwait(false);
            throw;
        }
        var profiles = await recording.StopAsync().ConfigureAwait(false);
        return profiles[kind];
    }
}
