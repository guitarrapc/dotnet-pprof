using System.Diagnostics;

namespace DotNetPprof.EventPipe;

/// <summary>
/// PROTOTYPE. The CPU time the OS counted for each thread of a process, read at the start and the end of a recording
/// and, with an interval, in between. The runtime's sampler says where a thread was; this says how much CPU it used.
/// </summary>
internal sealed class ThreadCpuLog
{
    /// <summary>Stopwatch ticks of a reading, and the CPU nanoseconds of each thread (OS thread id) so far.</summary>
    public List<(long Ticks, Dictionary<int, long> Nanos)> Readings { get; } = [];

    private readonly int _pid;
    private readonly Thread? _poller;
    private readonly ManualResetEventSlim _stop = new();

    public static int IntervalMs => int.TryParse(Environment.GetEnvironmentVariable("DOTNET_PPROF_CPU_INTERVAL"), out var ms) ? ms : 0;
    public static bool Enabled => Environment.GetEnvironmentVariable("DOTNET_PPROF_CPU_CORRECTION") == "1";

    public ThreadCpuLog(int pid)
    {
        _pid = pid;
        Read();
        var interval = IntervalMs;
        if (interval > 0)
        {
            _poller = new Thread(() =>
            {
                var id = ProfilerThreads.AddCurrent();
                try { while (!_stop.Wait(interval)) Read(); }
                finally { ProfilerThreads.Remove(id); }
            }) { IsBackground = true, Name = "dotnet-pprof cpu" };
            _poller.Start();
        }
    }

    public void Stop()
    {
        _stop.Set();
        _poller?.Join();
        Read();
    }

    private void Read()
    {
        var nanos = new Dictionary<int, long>();
        var ticks = Stopwatch.GetTimestamp();
        try
        {
            if (OperatingSystem.IsLinux())
            {
                foreach (var dir in Directory.EnumerateDirectories($"/proc/{_pid}/task"))
                {
                    if (!int.TryParse(Path.GetFileName(dir), out var tid)) continue;
                    try
                    {
                        // schedstat: nanoseconds on a CPU, nanoseconds waiting for one, time slices.
                        var text = File.ReadAllText(Path.Combine(dir, "schedstat"));
                        nanos[tid] = long.Parse(text.AsSpan(0, text.IndexOf(' ')));
                    }
                    catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException) { }
                }
            }
            else
            {
                using var process = Process.GetProcessById(_pid);
                foreach (ProcessThread thread in process.Threads)
                {
                    try { nanos[thread.Id] = thread.TotalProcessorTime.Ticks * 100; }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                }
            }
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        lock (Readings) Readings.Add((ticks, nanos));
    }
}
