using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace Service;

/// <summary>
/// The load driver. For each scenario it starts a fresh server process, warms it up, and then:
/// <list type="number">
/// <item>Latency: requests at a fixed rate (open loop, so a slow server is not sent less, and each latency is
/// measured from when the request was due). A profile is taken through the pprof endpoint in the middle. The
/// latencies are split into the windows before, while recording, while stopping (the conversion), and after.</item>
/// <item>Throughput: as many requests as a fixed number of clients can send (closed loop), while a second profile
/// records.</item>
/// </list>
/// "none" is the same without a profile. The server's peak memory, its CPU time per request, the temporary files of
/// the recording and the profile's size are reported too.
/// </summary>
internal static class Load
{
    private sealed record Scenario(string Name, string? Endpoint, bool NoPprof = false);

    private static string? _save;
    private static int _saved;

    private sealed record Run(
        string Scenario, double Rps, double P50, double P99, double P999, double StopMs, double StopP99, double StopMax,
        double CpuUsPerRequest, double PeakRssMb, double TempMb, double ProfileKb, int Errors, double ExtraGcPauseMs);

    public static async Task<int> RunAsync(string[] args)
    {
        var server = Arg(args, "--server") ?? throw new ArgumentException("--server <Service.dll or the AOT executable> is required");
        var runs = int.Parse(Arg(args, "--runs") ?? "3");
        var seconds = args.Contains("--soak") ? 0 : int.Parse(Arg(args, "--seconds") ?? "10");
        var idleThreads = int.Parse(Arg(args, "--idle-threads") ?? "200");
        var clients = int.Parse(Arg(args, "--clients") ?? "32");
        var rateArg = Arg(args, "--rate") ?? "auto";
        // --save <dir>: keep each profile, to read its header (go tool pprof -comments: samples, lost records).
        _save = Arg(args, "--save");
        if (_save is not null) Directory.CreateDirectory(_save);
        var aot = !server.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var all = new List<Scenario>
        {
            new("none", null), new("cpu", "profile"), new("wall", "wall"), new("block", "block"),
        };
        if (!aot) all.AddRange([new("allocs", "allocs"), new("mutex", "mutex"), new("heap", "heap")]);
        var only = Arg(args, "--scenario")?.Split(',');
        // "no-pprof": the server without MapPprof, only when asked: with "none" (MapPprof, nobody profiles) it is what the endpoints cost idle.
        if (only?.Contains("no-pprof") == true) all.Insert(0, new("no-pprof", null, NoPprof: true));
        var scenarios = only is null ? all : all.Where(s => s.Name == "none" || only.Contains(s.Name)).ToList();
        if (args.Contains("--soak")) return await Soak(server, scenarios.Where(s => s.Endpoint is not null).ToList(), args, idleThreads);

        // The server gets all CPUs but the last, the driver the last one, so they do not take each other's time.
        var pin = OperatingSystem.IsLinux() && Environment.ProcessorCount >= 4 && File.Exists("/usr/bin/taskset") && !args.Contains("--no-pin");
        if (pin && OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = (nint)(1L << (Environment.ProcessorCount - 1));
        var serverCpus = pin ? Environment.ProcessorCount - 1 : Environment.ProcessorCount;

        double rate;
        if (rateArg == "auto")
        {
            await using var s = await ServerProcess.StartAsync(server, idleThreads, pin);
            await OpenLoop(s.Client, 500, TimeSpan.FromSeconds(3), null);
            var capacity = await ClosedLoop(s.Client, clients, TimeSpan.FromSeconds(5));
            rate = Math.Round(capacity * 0.5 / 100) * 100;
            Console.WriteLine($"# capacity {capacity:0} requests/s with {clients} clients; latency runs at {rate:0} requests/s (50 %)");
        }
        else rate = double.Parse(rateArg);

        Console.WriteLine($"# {(aot ? "NativeAOT" : "JIT")} server ({Path.GetFileName(server)}), {serverCpus} CPUs for the server{(pin ? " (pinned)" : "")}, " +
            $"{idleThreads} idle threads, {seconds} s recordings, {runs} runs (median), .NET {Environment.Version}");
        var results = new List<Run>();
        for (var r = 0; r < runs; r++)
            foreach (var scenario in scenarios)
            {
                var run = await RunScenario(server, scenario, rate, seconds, clients, idleThreads, pin);
                Console.WriteLine($"  run {r + 1} {run.Scenario,-7} rps={run.Rps:0} p99={run.P99:0.0}ms stop={run.StopMs:0}ms stop-max={run.StopMax:0.0}ms errors={run.Errors}");
                results.Add(run);
            }

        Print(results, scenarios.Select(s => s.Name).ToList(), rate);
        return results.Any(r => r.Errors > 0) ? 1 : 0;
    }

    private static async Task<Run> RunScenario(string server, Scenario scenario, double rate, int seconds, int clients, int idleThreads, bool pin)
    {
        await using var s = await ServerProcess.StartAsync(server, idleThreads, pin, scenario.NoPprof);
        var http = s.Client;
        // Warm up: tiered JIT (to the optimized code), connections, caches.
        await OpenLoop(http, rate, TimeSpan.FromSeconds(10), null);
        await ClosedLoop(http, clients, TimeSpan.FromSeconds(2));

        using var temp = new TempFileWatch(s.ProcessId);
        var before = await Stats(http);

        // 1. Latency at a fixed rate, with a profile in the middle.
        var marks = new Marks();
        var latencies = await OpenLoop(http, rate, null, async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            await TakeProfile(http, scenario, seconds, marks);
            await Task.Delay(TimeSpan.FromSeconds(3));
        });
        var afterLatency = await Stats(http);

        // 2. Throughput of a fixed number of clients while recording.
        var rpsMarks = new Marks();
        double rps = 0;
        var profiled = TakeProfile(http, scenario, seconds, rpsMarks, onRecording: async () =>
            rps = await ClosedLoop(http, clients, TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(500)));
        await profiled;
        var after = await Stats(http);

        var recording = latencies.Where(l => l.Due >= marks.Recording && l.Due < marks.Recorded).ToList();
        var stopping = latencies.Where(l => l.Due >= marks.Recorded && l.Due < marks.Done + Stopwatch.Frequency).ToList();
        var requests = latencies.Count;
        return new Run(scenario.Name, rps,
            Percentile(recording, 0.50), Percentile(recording, 0.99), Percentile(recording, 0.999),
            (marks.Done - marks.Recorded) * 1000.0 / Stopwatch.Frequency,
            Percentile(stopping, 0.99), stopping.Count == 0 ? 0 : stopping.Max(l => l.Ms),
            (afterLatency.CpuMs - before.CpuMs) * 1000 / Math.Max(1, requests),
            after.PeakRssKb / 1024.0, temp.MaxBytes / 1024.0 / 1024.0, Math.Max(marks.ProfileBytes, rpsMarks.ProfileBytes) / 1024.0,
            latencies.Count(l => !l.Ok) + marks.Errors + rpsMarks.Errors,
            afterLatency.PauseMs - before.PauseMs);
    }

    /// <summary>When the profile started recording, stopped recording (by the clock) and arrived; all Stopwatch ticks.</summary>
    private sealed class Marks
    {
        public long Recording, Recorded, Done;
        public long ProfileBytes;
        public int Errors;
    }

    private static async Task TakeProfile(HttpClient http, Scenario scenario, int seconds, Marks marks, Func<Task>? onRecording = null)
    {
        if (scenario.Endpoint is null)
        {
            marks.Recording = Stopwatch.GetTimestamp();
            marks.Recorded = marks.Recording + seconds * Stopwatch.Frequency;
            var work = onRecording?.Invoke() ?? Task.Delay(TimeSpan.FromSeconds(seconds));
            await Task.WhenAll(work, Task.Delay(TimeSpan.FromSeconds(seconds)));
            marks.Done = Stopwatch.GetTimestamp();
            return;
        }
        // The endpoint starts recording when the request arrives, and answers when the profile is made (its headers
        // come early only for a stop that would outlast go tool pprof's wait for them).
        marks.Recording = Stopwatch.GetTimestamp();
        marks.Recorded = marks.Recording + seconds * Stopwatch.Frequency;
        var request = http.GetAsync($"/debug/pprof/{scenario.Endpoint}?seconds={seconds}", HttpCompletionOption.ResponseHeadersRead);
        var during = onRecording?.Invoke() ?? Task.CompletedTask;
        using var response = await request;
        await during;
        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"  {scenario.Name}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            marks.Errors++;
            marks.Done = Stopwatch.GetTimestamp();
            return;
        }
        var body = response.Content.ReadAsByteArrayAsync();
        try
        {
            var bytes = await body;
            marks.ProfileBytes = bytes.Length;
            if (_save is not null) await File.WriteAllBytesAsync(Path.Combine(_save, $"{scenario.Name}-{Interlocked.Increment(ref _saved)}.pb.gz"), bytes);
        }
        catch (HttpRequestException e)
        {
            Console.Error.WriteLine($"  {scenario.Name} ({(onRecording is null ? "latency" : "throughput")} run): {e.Message} {e.InnerException?.GetType().Name}: {e.InnerException?.Message}");
            marks.Errors++;
        }
        marks.Done = Stopwatch.GetTimestamp();
    }

    private readonly record struct Latency(long Due, double Ms, bool Ok);

    /// <summary>
    /// Requests at <paramref name="rate"/> per second, each measured from when it was due, until
    /// <paramref name="duration"/> passed or <paramref name="during"/> completed.
    /// </summary>
    private static async Task<List<Latency>> OpenLoop(HttpClient http, double rate, TimeSpan? duration, Func<Task>? during)
    {
        var results = new List<Latency>(200_000);
        var pending = new List<Task>(200_000);
        var stop = false;
        var interval = Stopwatch.Frequency / rate;
        var sender = new Thread(() =>
        {
            var start = Stopwatch.GetTimestamp();
            var end = duration is { } d ? start + (long)(d.TotalSeconds * Stopwatch.Frequency) : long.MaxValue;
            var next = (double)start;
            var i = 0;
            while (!Volatile.Read(ref stop))
            {
                var now = Stopwatch.GetTimestamp();
                if (now >= end) break;
                while (next <= now)
                {
                    pending.Add(Send(http, i++, (long)next, results));
                    next += interval;
                }
                if (next - Stopwatch.GetTimestamp() > Stopwatch.Frequency / 1000) Thread.Sleep(1);
                else Thread.SpinWait(50);
            }
        }) { IsBackground = true, Name = "load sender" };
        sender.Start();
        if (during is not null)
        {
            await during();
            Volatile.Write(ref stop, true);
        }
        while (sender.IsAlive) await Task.Delay(50);
        await Task.WhenAll(pending);
        return results;
    }

    private static readonly string[] Paths = ["/orders", "/orders", "/orders", "/orders", "/orders", "/orders", "/io", "/io", "/io", "/cache?key="];

    private static async Task Send(HttpClient http, int i, long due, List<Latency> results)
    {
        var path = Paths[i % Paths.Length];
        if (path.EndsWith('=')) path += i;
        var ok = false;
        try
        {
            using var response = await http.GetAsync(path).ConfigureAwait(false);
            await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
            ok = response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { }
        var ms = (Stopwatch.GetTimestamp() - due) * 1000.0 / Stopwatch.Frequency;
        lock (results) results.Add(new Latency(due, ms, ok));
    }

    /// <summary>Requests per second of <paramref name="clients"/> clients that each send the next request when the last one is answered.</summary>
    private static async Task<double> ClosedLoop(HttpClient http, int clients, TimeSpan duration)
    {
        var end = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        var start = Stopwatch.GetTimestamp();
        var counts = await Task.WhenAll(Enumerable.Range(0, clients).Select(async c =>
        {
            var n = 0;
            for (var i = c; Stopwatch.GetTimestamp() < end; i += clients)
            {
                var path = Paths[i % Paths.Length];
                if (path.EndsWith('=')) path += i;
                using var response = await http.GetAsync(path).ConfigureAwait(false);
                await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
                if (response.IsSuccessStatusCode) n++;
            }
            return n;
        }));
        return counts.Sum() / ((Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency);
    }

    /// <summary>
    /// --soak: what a long recording and repeated recordings cost. For each scenario and each length in --seconds
    /// (a list, for example 10,30,60,120), a fresh server serves --rate requests per second while --repeat profiles of
    /// that length are taken one after another. After each: the stop time, the peak RSS so far, and 3 s later what is
    /// left (RSS, GC heap, threads, file descriptors), against the same numbers before the first profile.
    /// </summary>
    private static async Task<int> Soak(string server, List<Scenario> scenarios, string[] args, int idleThreads)
    {
        var lengths = (Arg(args, "--seconds") ?? "10,30,60,120").Split(',').Select(int.Parse).ToArray();
        var repeat = int.Parse(Arg(args, "--repeat") ?? "1");
        var rate = double.Parse(Arg(args, "--rate") ?? "2000");
        var pin = OperatingSystem.IsLinux() && Environment.ProcessorCount >= 4 && File.Exists("/usr/bin/taskset") && !args.Contains("--no-pin");
        if (pin && OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = (nint)(1L << (Environment.ProcessorCount - 1));
        var aot = !server.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"# soak: {(aot ? "NativeAOT" : "JIT")} server, {rate:0} requests/s, {idleThreads} idle threads, {repeat} profiles per length, .NET {Environment.Version}");
        Console.WriteLine("| profile | length | # | stop | p99 / max while stopping | peak RSS | RSS after | GC heap after | after full GC: heap / RSS | threads after | fds after | profile |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        var errors = 0;
        foreach (var scenario in scenarios)
            foreach (var seconds in lengths)
            {
                await using var s = await ServerProcess.StartAsync(server, idleThreads, pin);
                var http = s.Client;
                await OpenLoop(http, rate, TimeSpan.FromSeconds(10), null);
                await Task.Delay(TimeSpan.FromSeconds(3));
                var before = await Stats(http);
                var beforeGc = await Stats(http, fullGc: true);
                Console.WriteLine($"| {scenario.Name} | {seconds} s | before | - | - | {before.PeakRssKb / 1024.0:0} MB | {before.RssKb / 1024.0:0} MB | " +
                    $"{before.GcHeapKb / 1024.0:0} MB | {beforeGc.GcHeapKb / 1024.0:0} / {beforeGc.RssKb / 1024.0:0} MB | {before.Threads} | {before.Fds} | - |");
                for (var i = 1; i <= repeat; i++)
                {
                    var marks = new Marks();
                    var latencies = await OpenLoop(http, rate, null, async () =>
                    {
                        await TakeProfile(http, scenario, seconds, marks);
                        await Task.Delay(TimeSpan.FromSeconds(1));
                    });
                    errors += marks.Errors;
                    await Task.Delay(TimeSpan.FromSeconds(3));
                    var after = await Stats(http);
                    // Only after the last profile: a forced collection in between would change what the next one measures.
                    var afterGc = i == repeat ? await Stats(http, fullGc: true) : null;
                    var stopping = latencies.Where(l => l.Due >= marks.Recorded && l.Due < marks.Done + Stopwatch.Frequency).ToList();
                    Console.WriteLine($"| {scenario.Name} | {seconds} s | {i} | {(marks.Done - marks.Recorded) * 1000.0 / Stopwatch.Frequency:0} ms | " +
                        $"{Percentile(stopping, 0.99):0.0} / {(stopping.Count == 0 ? 0 : stopping.Max(l => l.Ms)):0.0} | " +
                        $"{after.PeakRssKb / 1024.0:0} MB | {after.RssKb / 1024.0:0} MB | {after.GcHeapKb / 1024.0:0} MB | " +
                        $"{(afterGc is null ? "-" : $"{afterGc.GcHeapKb / 1024.0:0} / {afterGc.RssKb / 1024.0:0} MB")} | {after.Threads} | {after.Fds} | " +
                        $"{marks.ProfileBytes / 1024.0:0} KB |");
                }
            }
        return errors > 0 ? 1 : 0;
    }

    private static async Task<ProcessStats> Stats(HttpClient http, bool fullGc = false) =>
        JsonSerializer.Deserialize(await http.GetStringAsync(fullGc ? "/stats?gc=true" : "/stats"), ServiceJson.Default.ProcessStats)!;

    private static double Percentile(List<Latency> latencies, double p)
    {
        if (latencies.Count == 0) return 0;
        var sorted = latencies.Select(l => l.Ms).Order().ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];
    }

    private static void Print(List<Run> results, List<string> order, double rate)
    {
        static double Median(IEnumerable<double> values)
        {
            var v = values.Order().ToArray();
            return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
        }
        var none = results.Where(r => r.Scenario == "none").ToList();
        var baseRps = none.Count > 0 ? Median(none.Select(r => r.Rps)) : 0;
        var baseCpu = none.Count > 0 ? Median(none.Select(r => r.CpuUsPerRequest)) : 0;
        Console.WriteLine();
        Console.WriteLine($"Latency at {rate:0} requests/s while recording (ms), throughput of the clients while recording, and the stop:");
        Console.WriteLine();
        Console.WriteLine("| profile | throughput | p50 | p99 | p99.9 | stop | p99 / max while stopping | CPU per request | peak RSS | temp files | profile |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var name in order)
        {
            var rs = results.Where(r => r.Scenario == name).ToList();
            if (rs.Count == 0) continue;
            var rps = Median(rs.Select(r => r.Rps));
            var cpu = Median(rs.Select(r => r.CpuUsPerRequest));
            var tput = name == "none" || baseRps == 0 ? $"{rps:0}/s" : $"{rps:0}/s ({(rps / baseRps - 1) * 100:+0.0;-0.0} %)";
            var cpuText = name == "none" || baseCpu == 0 ? $"{cpu:0} us" : $"{cpu:0} us ({(cpu / baseCpu - 1) * 100:+0;-0} %)";
            Console.WriteLine($"| {name} | {tput} | {Median(rs.Select(r => r.P50)):0.0} | {Median(rs.Select(r => r.P99)):0.0} | {Median(rs.Select(r => r.P999)):0.0} | " +
                $"{(name == "none" ? "-" : $"{Median(rs.Select(r => r.StopMs)):0} ms")} | {Median(rs.Select(r => r.StopP99)):0.0} / {Median(rs.Select(r => r.StopMax)):0.0} | " +
                $"{cpuText} | {Median(rs.Select(r => r.PeakRssMb)):0} MB | {Median(rs.Select(r => r.TempMb)):0.0} MB | " +
                $"{(name == "none" ? "-" : $"{Median(rs.Select(r => r.ProfileKb)):0} KB")} |");
        }
        var errors = results.Sum(r => r.Errors);
        if (errors > 0) Console.WriteLine($"\n{errors} failed requests or profiles.");
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}

/// <summary>The largest total size of the recording's temporary files (EventPipe's nettrace) seen while it runs.</summary>
internal sealed class TempFileWatch : IDisposable
{
    private readonly Timer _timer;
    private long _max;

    public TempFileWatch(int serverPid) => _timer = new Timer(_ =>
    {
        long total = 0;
        try
        {
            foreach (var f in new DirectoryInfo(Path.GetTempPath()).EnumerateFiles($"dotnet-pprof-{serverPid}-*"))
                try { total += f.Length; } catch (IOException) { }
        }
        catch (IOException) { }
        if (total > Interlocked.Read(ref _max)) Interlocked.Exchange(ref _max, total);
    }, null, 0, 100);

    public long MaxBytes => Interlocked.Read(ref _max);

    public void Dispose() => _timer.Dispose();
}

/// <summary>A server process on a free port, stopped on dispose.</summary>
internal sealed class ServerProcess : IAsyncDisposable
{
    private readonly Process _process;
    public HttpClient Client { get; }
    public int ProcessId { get; private set; }

    private ServerProcess(Process process, int port)
    {
        _process = process;
        Client = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 1024, PooledConnectionLifetime = Timeout.InfiniteTimeSpan })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromMinutes(5),
        };
    }

    public static async Task<ServerProcess> StartAsync(string server, int idleThreads, bool pin, bool noPprof = false)
    {
        var port = FreePort();
        var serverArgs = $"server --port {port} --idle-threads {idleThreads}{(noPprof ? " --no-pprof" : "")}";
        var (file, arguments) = server.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? ("dotnet", $"\"{server}\" {serverArgs}")
            : (server, serverArgs);
        if (pin) (file, arguments) = ("taskset", $"-c 0-{Environment.ProcessorCount - 2} {file} {arguments}");
        var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = false })!;
        var ready = process.StandardOutput.ReadLineAsync();
        if (await Task.WhenAny(ready, Task.Delay(TimeSpan.FromSeconds(30))) != ready || ready.Result != "ready")
        {
            process.Kill();
            throw new InvalidOperationException("the server did not start");
        }
        // The server's log (warnings and errors only): a profile that failed says why there.
        _ = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line) Console.Error.WriteLine("  server: " + line);
        });
        // taskset executes the server in its own process: the pid is the server's, which names its temp files.
        return new ServerProcess(process, port) { ProcessId = process.Id };
    }

    private static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        try { _process.Kill(); } catch (InvalidOperationException) { }
        await _process.WaitForExitAsync();
        _process.Dispose();
    }
}
