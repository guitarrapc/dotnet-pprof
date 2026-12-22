namespace DotNetPprof.EventPipe;

/// <summary>
/// Copies the events of a session to its trace file. The runtime ends a session only after it has sent every event, so
/// the stream is read to its end also when the file cannot be written any more (a full disk): a copy that gave up
/// there would leave the runtime waiting to send, and the stop waiting for the runtime, forever.
/// </summary>
internal sealed class TraceCopy
{
    private readonly Stream _file;

    public TraceCopy(Stream events, Stream file)
    {
        _file = file;
        Completion = CopyAsync(events);
    }

    /// <summary>Ends with the stream; fails with the write error, if there was one.</summary>
    public Task Completion { get; }

    /// <summary>Why the trace is not whole: the file could not be written. Null as long as it could.</summary>
    public Exception? WriteError { get; private set; }

    private async Task CopyAsync(Stream events)
    {
        var buffer = new byte[80 * 1024];
        while (await events.ReadAsync(buffer).ConfigureAwait(false) is var count and > 0)
        {
            if (WriteError is not null) continue;
            try { await _file.WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false); }
            catch (Exception e)
            {
                WriteError = new IOException($"the runtime's events could not be saved in {Path.GetTempPath()}: {e.Message}", e);
            }
        }
        if (WriteError is not null) throw WriteError;
    }
}
