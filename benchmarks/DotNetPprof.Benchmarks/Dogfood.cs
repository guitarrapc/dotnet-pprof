using System.Diagnostics;
using DotNetPprof;

/// <summary>
/// dotnet-pprof profiles itself: it starts the Overhead app recording one scenario, attaches to that process
/// from outside (EventPipe: the runtime's sampler, so the profiler's own reader thread is in the cpu profile,
/// and allocations), and writes cpu.pb.gz and allocs.pb.gz of the profiler at work.
///   dogfood &lt;overhead.dll&gt; &lt;scenario&gt; &lt;out-dir&gt; [seconds]
/// </summary>
internal static class Dogfood
{
    public static async Task<int> Run(string[] args)
    {
        var (overhead, scenario, dir) = (args[0], args[1], args[2]);
        var seconds = args.Length > 3 ? args[3] : "10";
        Directory.CreateDirectory(dir);
        using var child = Process.Start(new ProcessStartInfo("dotnet", [overhead, "--scenario", scenario, "--seconds", seconds, "--dogfood"])
        {
            RedirectStandardOutput = true,
        })!;
        // The child prints "recording" once its profile runs.
        while (await child.StandardOutput.ReadLineAsync() is { } line)
        {
            Console.WriteLine(line);
            if (line.StartsWith("recording", StringComparison.Ordinal)) break;
        }
        var recording = ProfileRecording.Start([ProfileKind.Cpu, ProfileKind.Allocs], child.Id, CpuSampler.Runtime);
        await Task.Delay(TimeSpan.FromSeconds(double.Parse(seconds) * 0.8));
        var profiles = await recording.StopAsync();
        foreach (var (kind, profile) in profiles)
        {
            await using var file = File.Create(Path.Combine(dir, $"{kind.ToString().ToLowerInvariant()}.pb.gz"));
            profile.WriteGzip(file);
        }
        Console.Write(await child.StandardOutput.ReadToEndAsync());
        await child.WaitForExitAsync();
        return child.ExitCode;
    }
}
