using System.Diagnostics;
using DotNetPprof.Native.Sampling.Linux;

namespace DotNetPprof.EventPipe;

/// <summary>
/// Copies the events of a session to its trace file. The runtime ends a session only after it has sent every event, so
/// the stream is read to its end also when the file cannot be written any more (a full disk): a copy that gave up
/// there would leave the runtime waiting to send, and the stop waiting for the runtime, forever.
/// </summary>
/// <remarks>
/// It has a thread of its own, not the thread pool: at Environment.Exit the runtime sends its last events before
/// anything else of the exit, and with a pool whose threads are all blocked nobody would read them, so the process would
/// never end. The thread is in no profile (<see cref="ProfilerThreads"/>), until <see cref="Dispose"/>.
/// </remarks>
internal sealed class TraceCopy : IDisposable
{
    private readonly Stream _file;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ProfilerThread? _thread;

    public TraceCopy(Stream events, Stream file)
    {
        _file = file;
        using var started = new ManualResetEventSlim();
        var before = Stopwatch.GetTimestamp();
        var thread = new Thread(() =>
        {
            _thread = ProfilerThreads.AddCurrent(before);
            started.Set();
            try
            {
                Copy(events);
                _completion.SetResult();
            }
            catch (Exception e) { _completion.SetException(e); }
            finally { _thread.Ended(); }
        }) { IsBackground = true, Name = "dotnet-pprof event reader" };
        thread.UnsafeStart();
        // The samplers of the recording may run already: the thread is known as the profiler's before the recording begins.
        started.Wait();
    }

    /// <summary>Ends with the stream; fails with the write error, if there was one.</summary>
    public Task Completion => _completion.Task;

    /// <summary>Waits for the end without failing. False when it did not come in time.</summary>
    public bool WaitForEnd(TimeSpan timeout)
    {
        try { return Completion.Wait(timeout); }
        catch (AggregateException) { return true; }
    }

    /// <summary>Why the trace is not whole: the file could not be written. Null as long as it could.</summary>
    public Exception? WriteError { get; private set; }

    /// <summary>
    /// The recording is over, and its OS samplers have stopped. Not at the end of the thread: at a process exit the
    /// stream ends while they still run, and they read the thread's last records later.
    /// </summary>
    public void Dispose() => ProfilerThreads.Remove(_thread);

    private void Copy(Stream events)
    {
        var buffer = new byte[80 * 1024];
        var systemTime = SystemTime();
        while (events.Read(buffer, 0, buffer.Length) is var count and > 0)
        {
            if (WriteError is null)
            {
                try { _file.Write(buffer, 0, count); }
                catch (Exception e)
                {
                    WriteError = new IOException($"the runtime's events could not be saved in {Path.GetTempPath()}: {e.Message}", e);
                }
            }
            var now = SystemTime();
            ProfilerThreads.AddCopySystemTime(now - systemTime);
            systemTime = now;
        }
        if (WriteError is not null) throw WriteError;
    }

    private static long SystemTime() => OperatingSystem.IsLinux() ? LinuxInterop.SystemTimeNanos(thread: true) : 0;
}
