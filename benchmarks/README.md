# Profiler overhead

What a recording costs the app it profiles. Three tools:

- **Service**: a web API under load, profiled through `MapPprof` the way a service is (see
  [Web API under load](#web-api-under-load) below).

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

## Web API under load

`benchmarks/Service` is a small ASP.NET Core API with the usual kinds of work. `/orders` does LINQ over a catalog and writes a JSON response (CPU and allocations). `/io` waits 10 ms like a database call, so many requests are in flight. `/cache` reads a dictionary behind a lock. The process also has 200 idle threads, like the pools of a larger service: the OS samplers open one perf event per thread and CPU.

The driver starts a fresh server for each scenario and warms it up for 10 s. Then it measures two things.

- **Latency:** requests are sent at a fixed rate, 50 % of the measured capacity. The test is open loop: a slow server is not sent fewer requests, and each latency counts from when the request was due. A profile is taken from `/debug/pprof/...?seconds=10` in the middle of the run. Latencies are reported while recording and while the profile stops and converts ("while stopping": from the end of the recording until 1 s after the response).
- **Throughput:** 32 clients each send their next request as soon as the last one is answered (closed loop), while a second profile records.

The driver also reports the server's CPU time per request, including the stop's conversion. It reports the server's peak RSS (VmHWM), the largest size of the recording's temporary files, and the size of the profile. On Linux with 4 or more CPUs, the server is pinned to all CPUs but the last one, and the driver runs on the last one (`taskset`).

```sh
dotnet build benchmarks/Service -c Release -p:PublishAot=false -o /tmp/svc-jit
dotnet publish benchmarks/Service -c Release -o /tmp/svc-aot
dotnet /tmp/svc-jit/Service.dll load --server /tmp/svc-jit/Service.dll    # JIT server
dotnet /tmp/svc-jit/Service.dll load --server /tmp/svc-aot/Service        # NativeAOT server
#   [--runs 3] [--seconds 10] [--rate auto|N] [--clients 32] [--idle-threads 200] [--scenario cpu,wall] [--no-pin]
```

### Results (Linux x64, 4 vCPUs (Xeon 2.1 GHz, 3 for the server), .NET 10.0.16, 10 s recordings, median of 3 runs)

JIT server, latency at 4000 requests/s (capacity 7963/s):

| profile | throughput | p50 | p99 | p99.9 | stop | p99 / max while stopping | CPU per request | peak RSS | temp files | profile |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| none | 7944/s | 1.8 | 16.0 | 19.0 | - | 16.0 / 21.4 | 284 us | 145 MB | 0.0 MB | - |
| cpu | 7839/s (-1.3 %) | 1.7 | 16.1 | 19.3 | 1015 ms | 18.0 / 29.7 | 317 us (+12 %) | 227 MB | 4.8 MB | 116 KB |
| wall | 7985/s (+0.5 %) | 1.5 | 16.0 | 19.9 | 1093 ms | 17.0 / 27.1 | 325 us (+14 %) | 240 MB | 3.9 MB | 205 KB |
| block | 8011/s (+0.8 %) | 1.6 | 16.0 | 19.0 | 712 ms | 16.3 / 23.0 | 306 us (+8 %) | 193 MB | 4.5 MB | 22 KB |
| allocs | 7927/s (-0.2 %) | 1.6 | 16.1 | 19.0 | 1004 ms | 17.2 / 22.4 | 311 us (+10 %) | 198 MB | 16.0 MB | 8 KB |
| mutex | 8010/s (+0.8 %) | 1.6 | 16.0 | 18.5 | 620 ms | 16.9 / 24.0 | 298 us (+5 %) | 190 MB | 6.5 MB | 2 KB |
| heap | 7725/s (-2.8 %) | 1.5 | 15.9 | 19.0 | 1110 ms | 17.9 / 26.9 | 308 us (+8 %) | 215 MB | 23.2 MB | 8 KB |

NativeAOT server, latency at 3400 requests/s (capacity 6840/s; allocs, mutex and heap are not available under AOT):

| profile | throughput | p50 | p99 | p99.9 | stop | p99 / max while stopping | CPU per request | peak RSS | temp files | profile |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| none | 6874/s | 2.3 | 17.4 | 20.5 | - | 17.1 / 21.4 | 307 us | 64 MB | 0.0 MB | - |
| cpu | 6851/s (-0.3 %) | 1.8 | 17.5 | 21.0 | 389 ms | 19.5 / 27.5 | 339 us (+10 %) | 159 MB | 0.0 MB | 189 KB |
| wall | 6698/s (-2.6 %) | 1.8 | 17.3 | 20.6 | 400 ms | 25.6 / 36.8 | 323 us (+5 %) | 147 MB | 0.0 MB | 312 KB |
| block | 6847/s (-0.4 %) | 1.9 | 17.2 | 19.9 | 264 ms | 20.2 / 27.7 | 323 us (+5 %) | 133 MB | 0.0 MB | 30 KB |

What this shows:

- **Steady state:** while recording, throughput and latency stay within the run-to-run noise. Throughput of "none" ranged from 7563/s to 8015/s across runs. The p50 was lower with a profile in every run. That was measured, but its cause was not checked.
- **The stop is the visible cost.** It takes 0.6 to 1.1 s under JIT and 0.3 to 0.4 s under AOT. During the stop, the worst request was up to about 15 ms slower and the p99 up to about 9 ms (wall under AOT: max 36.8 ms vs 21.4 ms, +15.4 ms; p99 25.6 ms vs 17.1 ms, +8.5 ms). The conversion takes CPU time from the app, which shows as the 5 to 14 % more CPU per request: the stop's work divided over the run's requests.
- **Memory:** peak RSS grows by 45 to 95 MB while a profile is converted (JIT 145 → 227 MB for cpu, AOT 64 → 159 MB). A memory-limited container needs that headroom.
- **Temporary files:** EventPipe writes up to 23 MB (heap) to the temp directory under JIT. The AOT profiles write none.
- **Block under JIT was refused in 1 of these 3 runs.** At about 400,000 context switches per second, the kernel dropped 1.0 % of the switch records in bursts. That is just over the 1 % limit (`NativeRecording.MaxLoss`), so the profile was refused rather than written with wrong values. The fix makes the switch buffer 1 MB per CPU instead of 256 KB. Where the locked-memory limit refuses that, the buffer is halved down to 256 KB. With 5 s recordings, the old size was refused in 6 of 16 profiles and the new size in 0 of 16 (largest loss 0.33 %). Measured again with the new size (3 runs, 10 s): block 7387/s (-1.4 %), p99 17.0 ms, stop 1253 ms, peak RSS 216 MB, no profile refused.
- **A refused profile now says why.** The endpoint holds back its headers until the profile is made, so a refusal gets an error status with its reason: `server response: 500 Internal Server Error - the block profile is not written: ...`. Before, the headers went out first, and the client saw only a connection reset. `--save <dir>` keeps the profiles, so their headers (`go tool pprof -comments`) show the lost records.
