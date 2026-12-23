// How an app that records ends by a signal or by Environment.Exit (scripts/smoke.sh): one way per argument.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DotNetPprof;

var mode = args.FirstOrDefault() ?? "plain";
using var stop = new CancellationTokenSource();
PosixSignalRegistration[] Handle(bool cancel) =>
    [.. new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGHUP }.Select(s => PosixSignalRegistration.Create(s, c => { c.Cancel = cancel; stop.Cancel(); }))];

// The app cancels the signal and shuts down by itself: its handler is registered before the profiler starts, or after.
var handlers = mode == "handled-before" ? Handle(cancel: true) : [];

using var profile = Pprof.Start(new()
{
    Cpu = "out/cpu.pb.gz",
    Allocs = "out/allocs.pb.gz",
    // Cannot be written: a failed profile is reported on stderr.
    Mutex = mode is "blocked-stderr" or "dispose-blocked-stderr" ? Path.Combine(Environment.ProcessPath!, "mutex.pb.gz") : "out/mutex.pb.gz",
});
if (mode == "handled-after") handlers = Handle(cancel: true);
// The app starts to shut down, but leaves the signal to end the process.
if (mode == "not-cancelled") handlers = Handle(cancel: false);

Work.Spin(500);
// Every thread of the pool is blocked, and more work waits before anything queued later.
if (mode is "blocked-pool" or "exit-blocked-pool" or "dispose-blocked-pool")
    for (var i = 0; i < 2000; i++) ThreadPool.QueueUserWorkItem(_ => Thread.Sleep(Timeout.Infinite));
Console.WriteLine("ready");
// Nobody reads stderr (the caller gave a pipe): it fills up, and every later write blocks.
if (mode == "blocked-stderr")
    new Thread(() => { while (true) Console.Error.Write(new string('x', 1000)); }) { IsBackground = true }.Start();

if (mode == "exit-blocked-pool") Environment.Exit(9);
if (mode == "dispose-blocked-pool")
{
    profile.Stop();
    // Again and again: a socket event that the pool should have handled was lost only once in a while.
    for (var i = 0; i < 20; i++)
        if (!Pprof.Start(new() { Cpu = "out/again.pb.gz", Allocs = "out/again-allocs.pb.gz" }).Stop().Succeeded) return 1;
    return 9;
}
// A write to stderr never returns, on every OS (a full pipe is hard to make on Windows), and Stop has something to report.
if (mode is "dispose-blocked-stderr" or "exit-blocked-stderr") Console.SetError(new BlockedWriter());
if (mode == "dispose-blocked-stderr")
{
    profile.Stop();
    return 9;
}
// A handler of the app that runs after the profiler's and stops the profile too, here and on another thread.
if (mode == "exit-blocked-stderr")
{
    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        profile.Stop();
        var other = new Thread(() => profile.Stop());
        other.Start();
        other.Join();
    };
    Environment.Exit(9);
}
// Main returns a result of its own while the exit of another thread writes the files.
if (mode == "exit-main-returns")
{
    new Thread(() => { stop.Cancel(); Environment.Exit(9); }) { IsBackground = true }.Start();
    stop.Token.WaitHandle.WaitOne();
    return 0;
}

while (!stop.IsCancellationRequested) Work.Spin(20);
Console.WriteLine("shutting down");
Work.AfterSignal(500);
Console.WriteLine("stopped by the app");
foreach (var handler in handlers) handler.Dispose();
return 0;

sealed class BlockedWriter : TextWriter
{
    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
    public override void Write(char value) => Thread.Sleep(Timeout.Infinite);
}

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
