using System.Security.Cryptography;
using DotNetPprof;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// Never expose this without protection in production.
app.MapPprof();

// Workloads with a known shape, so the profiles can be checked.
app.MapGet("/cpu", () => Workloads.HashLoop(200));
app.MapGet("/alloc", () => Workloads.AllocateStrings(200_000));
app.MapGet("/lock", () => Workloads.ContendOnLock(8, 200));

app.Run();

static class Workloads
{
    private static readonly Lock Gate = new();

    public static int HashLoop(int milliseconds)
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

    public static int AllocateStrings(int count)
    {
        var total = 0;
        for (var i = 0; i < count; i++)
            total += MakeString(i).Length;
        return total;
    }

    private static string MakeString(int i) => $"item-{i}-{Guid.NewGuid()}";

    public static int ContendOnLock(int threads, int milliseconds)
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
