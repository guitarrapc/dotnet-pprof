using System.Security.Cryptography;
using DotNetPprof;

// Go:
//   f, _ := os.Create("cpu.prof")
//   pprof.StartCPUProfile(f)
//   defer pprof.StopCPUProfile()
//
// .NET (this library): one line, the files are written when Main returns.
using var profile = Pprof.Start(new()
{
    Cpu = "out/cpu.pb.gz",
    Allocs = "out/allocs.pb.gz",
    Mutex = "out/mutex.pb.gz",
    // JIT code has no file: save it, so pprof -disasm can show its instructions (Linux).
    CodeDirectory = "out/code",
    // The Windows sampler runs only where it is asked for.
    CpuSampler = args.Contains("--os-sampler") ? CpuSampler.Os : CpuSampler.Auto,
});

Console.WriteLine($"hash rounds: {Work.Hash(1500)}");
Console.WriteLine($"string chars: {Work.Strings(2_000_000)}");
Console.WriteLine($"lock count: {Work.Contend(8, 1000)}");

// Environment.Exit skips Dispose (like os.Exit skips defer in Go); the session still writes on ProcessExit.
if (args.Contains("--exit")) Environment.Exit(3);
// Also when a stop runs already: the exit waits for its files.
if (args.Contains("--exit-while-stopping"))
{
    var stopping = profile.StopAsync();
    Environment.Exit(3);
}

static class Work
{
    private static readonly Lock Gate = new();

    public static int Hash(int milliseconds)
    {
        var data = new byte[4096];
        var end = Environment.TickCount64 + milliseconds;
        var n = 0;
        while (Environment.TickCount64 < end)
        {
            SHA256.HashData(data);
            n++;
        }
        return n;
    }

    public static long Strings(int count)
    {
        long total = 0;
        for (var i = 0; i < count; i++)
            total += MakeString(i).Length;
        return total;
    }

    private static string MakeString(int i) => $"item-{i}-{Guid.NewGuid()}";

    public static int Contend(int threads, int milliseconds)
    {
        var counter = 0;
        var end = Environment.TickCount64 + milliseconds;
        Parallel.For(0, threads, _ =>
        {
            while (Environment.TickCount64 < end)
            {
                lock (Gate)
                {
                    counter++;
                    Thread.SpinWait(2000);
                }
            }
        });
        return counter;
    }
}
