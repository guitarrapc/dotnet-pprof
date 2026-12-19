using BenchmarkDotNet.Running;

if (args.Length > 0 && args[0] == "encode-check") { EncodeCheck.Write(args[1]); return 0; }
if (args.Length > 0 && args[0] == "dogfood") return await Dogfood.Run(args[1..]);
if (args.Length > 0 && args[0] == "dogfood-stop")
{
    // The stop-time work (AtStop) under dotnet-pprof's own allocs and cpu profiles, in-process.
    var bench = new DotNetPprof.Benchmarks.AtStop();
    bench.Setup();
    var dir = args.Length > 1 ? args[1] : "dogfood-stop";
    using (DotNetPprof.Pprof.Start(new() { Allocs = Path.Combine(dir, "allocs.pb.gz"), Cpu = Path.Combine(dir, "cpu.pb.gz"), CpuSampler = DotNetPprof.CpuSampler.Runtime }))
        for (var i = 0; i < 30; i++) { bench.NativeConvert(); bench.WriteGzip(); bench.NettraceRead(); }
    bench.Cleanup();
    return 0;
}
BenchmarkSwitcher.FromAssembly(typeof(Dogfood).Assembly).Run(args);
return 0;
