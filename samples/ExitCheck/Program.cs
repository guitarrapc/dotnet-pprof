// How an app that records ends by a signal (scripts/smoke.sh): one way per argument.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DotNetPprof;

var mode = args.FirstOrDefault() ?? "plain";
using var stop = new CancellationTokenSource();
PosixSignalRegistration[] Handle(bool cancel) =>
    [.. new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM }.Select(s => PosixSignalRegistration.Create(s, c => { c.Cancel = cancel; stop.Cancel(); }))];

// The app cancels the signal and shuts down by itself: its handler is registered before the profiler starts, or after.
var handlers = mode == "handled-before" ? Handle(cancel: true) : [];
// The app starts to shut down, but leaves the signal to end the process.
if (mode == "not-cancelled") handlers = Handle(cancel: false);

using var profile = Pprof.Start(new()
{
    Cpu = "out/cpu.pb.gz",
    Allocs = "out/allocs.pb.gz",
    // Cannot be written: a failed profile is reported on stderr.
    Mutex = mode == "blocked-stderr" ? Path.Combine(Environment.ProcessPath!, "mutex.pb.gz") : "out/mutex.pb.gz",
});
if (mode == "handled-after") handlers = Handle(cancel: true);

Work.Spin(500);
// Every thread of the pool is blocked, and work waits before anything the stop queues.
if (mode == "blocked-pool")
    for (var i = 0; i < 2000; i++) ThreadPool.QueueUserWorkItem(_ => Thread.Sleep(Timeout.Infinite));
Console.WriteLine("ready");
// Nobody reads stderr (the caller gave a pipe): it fills up, and every later write blocks.
if (mode == "blocked-stderr")
    new Thread(() => { while (true) Console.Error.Write(new string('x', 1000)); }) { IsBackground = true }.Start();

while (!stop.IsCancellationRequested) Work.Spin(20);
Work.AfterSignal(500);
Console.WriteLine("stopped by the app");
foreach (var handler in handlers) handler.Dispose();

static class Work
{
    public static void Spin(int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds) GC.KeepAlive(new byte[100]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void AfterSignal(int milliseconds) => Spin(milliseconds);
}
