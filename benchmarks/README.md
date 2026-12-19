# Profiler overhead

What a recording costs the app it profiles. Two tools:

- **Overhead**: a CPU-bound workload that allocates nothing runs on every core, without a profile and then
  with each set of profiles. It reports the slowdown, the extra CPU time of the process, the bytes allocated
  while recording (all of them are the profiler's) and the time and bytes of the stop (convert and write).

  ```sh
  dotnet build benchmarks/Overhead -c Release -p:PublishAot=false -o /tmp/ovh-jit && dotnet /tmp/ovh-jit/Overhead.dll
  dotnet publish benchmarks/Overhead -c Release -o /tmp/ovh-aot && /tmp/ovh-aot/Overhead
  ```

- **DotNetPprof.Benchmarks**: BenchmarkDotNet micro benchmarks of the hot paths (internals), and dotnet-pprof
  profiling itself:

  ```sh
  cd benchmarks/DotNetPprof.Benchmarks
  dotnet run -c Release -- --filter '*'                       # micro benchmarks (DOTNET_PPROF_BENCH_ELF=<app>.dbg for the AOT symbol table)
  dotnet run -c Release -- dogfood /tmp/ovh-jit/Overhead.dll cpu out   # cpu + allocs of the profiler while it records, from outside
  dotnet run -c Release -- dogfood-stop out                    # cpu + allocs of the stop-time work, in-process
  ```

## Results (Linux x64, 4 vCPUs, .NET 10.0.16, 4 busy threads, ~3 s recordings, median of 5)

| scenario | slowdown | allocated while recording | stop: allocated |
|---|---:|---:|---:|
| JIT cpu (OS sampler), before | 3.8% | 14.2 MB | 16.7 MB |
| JIT cpu (OS sampler), after | 2.6% | 0.15 MB | 10.9 MB |
| JIT block, before / after | 0% / 0% | 13.7 MB / 0.27 MB | 28.4 MB / 13.1 MB |
| AOT cpu, before / after (8.7 s) | 2.9% / 2.2% | 11.2 MB / 0.20 MB | 16.2 MB / 7.3 MB |
| AOT block, before / after (8.7 s) | 0% / 1.3% | 8.6 MB / 0.17 MB | 15.6 MB / 7.1 MB |
| JIT wall, before (runtime SampleProfiler) / after (OS) | 22% / 2.7% | ~0 / 0.34 MB | 88 MB / 12 MB |
| AOT wall, before (runtime SampleProfiler) / after (OS) | 42% / 5.5% | 2.7 MB / 0.46 MB | 37 MB / 7.7 MB |
| JIT cpu+wall+block, before / after | 26% / 1% | 44 MB / 0.33 MB | 140 MB / 15 MB |
| AOT cpu+wall+block, before / after | 103% / 2.6% | 56 MB / 0.45 MB | 76 MB / 8.5 MB |

The OS samplers' remaining cost is the kernel's sampling (an interrupt and a frame-pointer walk per
millisecond of CPU time, a record per context switch). The runtime's SampleProfiler, the wall profile's
source before (and still where perf_event refuses context switches), suspends every thread each
millisecond; together with block it also made each suspension a context switch to record.

Micro benchmarks (BenchmarkDotNet, ShortRun):

| | before | after |
|---|---:|---:|
| 1000 samples into a SampleSet | 103 us, 245 KB | 49 us, 78 KB (new stacks only) |
| /proc/self/maps scan (every 100 ms) | 179 us, 268 KB | 71 us, 64 B |
| pprof encode + gzip (11 KB profile) | 986 us, 1521 KB | 306 us, 128 KB |
| raw samples to profile (symbols, jitdump) | 9.4 ms, 10.4 MB | 5.7 ms, 8.5 MB |
| NativeAOT symbol table (9 MB .dbg) | 8.1 ms, 11.2 MB | 3.0 ms, 8.0 MB |
