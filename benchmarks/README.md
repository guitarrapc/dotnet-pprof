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
#   [--scenario no-pprof,...]   also a server without MapPprof: what the endpoints cost while nobody profiles
dotnet /tmp/svc-jit/Service.dll load --soak --server /tmp/svc-jit/Service.dll --scenario cpu,wall --seconds 10,30,60,120 --rate 4000
#   long recordings (one fresh server per length); --repeat 20 --seconds 10: twenty profiles one after another on one server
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

### While nobody profiles, long recordings, repeated recordings

Same machine, measured on 2026-12-21. Go's `net/http/pprof` is the model: the endpoints are always mapped, and a profile is recorded only while someone asks for it. So the cost when nobody asks, a long request (`seconds=120`), and many requests in a row matter more than continuous profiling, which is out of scope.

**While nobody profiles, `MapPprof` costs nothing measurable.** `none` maps the endpoints and is never asked; `no-pprof` is the same server without `MapPprof` (5 runs, median):

| server | throughput (range) | p99 | CPU per request | peak RSS |
|---|---:|---:|---:|---:|
| JIT, no-pprof | 8239/s (8174 to 8377) | 15.9 ms | 268 us | 146 MB |
| JIT, MapPprof | 8216/s (8150 to 8407) | 15.9 ms | 272 us | 140 MB |
| AOT, no-pprof | 7636/s (7291 to 7710) | 16.2 ms | 257 us | 75 MB |
| AOT, MapPprof | 7578/s (7505 to 7725) | 16.1 ms | 257 us | 74 MB |

The differences are smaller than the run-to-run range. `MapPprof` only adds routes: nothing is started, no thread, file or perf event exists until a request comes.

**Long recordings:** the stop time and the peak RSS for one profile of each length, one fresh server per length (4000 requests/s JIT, 3400/s AOT, one run each). Before the profile, the peak RSS was 127 to 148 MB (JIT) and 70 to 85 MB (AOT).

| profile | stop 10 / 30 / 60 / 120 s | peak RSS 10 / 30 / 60 / 120 s | profile size 10 / 120 s |
|---|---:|---:|---:|
| JIT cpu | 1.0 / 1.2 / 1.3 / 1.6 s | 229 / 220 / 241 / 261 MB | 111 / 403 KB |
| JIT wall | 1.1 / 1.4 / 1.8 / 1.9 s | 213 / 243 / 262 / 253 MB | 137 / 532 KB |
| JIT block | 0.8 / 0.8 / 0.9 / 0.9 s | 197 / 203 / 230 / 200 MB | 24 / 39 KB |
| JIT allocs | 0.8 / 1.2 / 1.7 / 2.6 s | 183 / 188 / 187 / 177 MB | 8 / 12 KB |
| JIT heap | 0.9 / 1.6 / 2.2 / 2.5 s | 182 / 207 / 223 / 259 MB | 10 / 13 KB |
| AOT cpu | 0.3 / 0.3 / 0.4 / 0.6 s | 128 / 151 / 175 / 188 MB | 121 / 544 KB |
| AOT wall | 0.4 / 0.6 / 0.6 / 0.6 s | 144 / 162 / 174 / 198 MB | 166 / 660 KB |
| AOT block | 0.3 / 0.2 / 0.3 / 0.3 s | 127 / 128 / 127 / 131 MB | 21 / 43 KB |

- A recording 12 times as long costs 1.5 to 2 times the stop and more peak memory with the OS samplers (cpu and wall: 14 to 19 % under JIT, 37 to 47 % under AOT): their samples are aggregated while recording, so what grows is the number of distinct stacks, not of samples. Block barely grows.
- The EventPipe profiles (allocs, heap) grow the most: their stop parses the whole recording, so it takes about 1 s more per minute recorded.
- During the stop, the worst request was 20 to 48 ms (JIT wall 60 s once had 72 ms, p99 43 ms; one run only).

**What is left after a profile.** 3 s after the response, and then after a forced full compacting GC (`/stats?gc=true`):

- The GC heap is back to what it was before the profile (JIT 7 to 18 MB, before 10 to 16 MB; AOT 12 to 14 MB, before 6 to 7 MB). Without the forced GC it is 20 to 100 MB: the conversion's garbage, which the GC collects when it next needs to.
- RSS after the full GC stays 23 to 38 MB (JIT) and 7 to 10 MB (AOT) above where it was. Under JIT most of that is code loaded on first use: the assemblies of the recording (TraceEvent and the runtime's diagnostics client) and the JIT code of the converter. It does not grow with more profiles (below).
- No thread, perf event or file is left open. The JIT server has 22 to 26 more non-socket file descriptors after its first profile: these are the assemblies loaded for it, each mapped once, and the count stays the same after that.

**Twenty profiles in a row** (10 s each, one server, with load), looking for anything that grows:

| | stop: 1st, then range | peak RSS after 1st / 5th / 20th | RSS after the 20th | threads | non-socket fds |
|---|---:|---:|---:|---:|---:|
| JIT cpu | 1208 ms, then 497 to 703 ms | 217 / 255 / 255 MB | 248 MB | 225 to 229 | 214 to 216 |
| JIT wall | 1358 ms, then 519 to 920 ms | 222 / 251 / 260 MB | 246 MB | 225 to 227 | 212 to 216 |
| AOT cpu | 326 ms, then 215 to 346 ms | 131 / 239 / 249 MB | 174 MB | 221 to 222 | - |
| AOT wall | 320 ms, then 248 to 378 ms | 158 / 194 / 217 MB | 192 MB | 220 to 221 | - |

(The AOT runs counted sockets in the file descriptors, which come and go with the driver's connections; the column is left out. The long AOT runs above, with sockets left out, had 11 before and 11 after every profile.)

- Nothing grows without bound: threads and file descriptors stay the same, the stop time is stable after the first profile (which also runs the converter's code for the first time), and the peak RSS levels off after a few profiles.
- Under AOT the peak RSS keeps rising for 5 to 15 profiles before it levels off (cpu 131 → 249 MB): each conversion leaves garbage that the GC has not collected yet when the next one starts. A forced full GC takes it back (above). A container with a memory limit makes the GC collect sooner (its heap limit follows the container's); that case was not measured here.

