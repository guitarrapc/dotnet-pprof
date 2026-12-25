# dotnet-pprof

Profile .NET apps with pprof, as easily as in Go. Add one line, then open the profile with `go tool pprof`: `top`, `list`, flame graphs, `-diff_base`.

![Flame graph of an ASP.NET Core API: Catalog.SearchV0 spends most of its time sorting](docs/images/readme-flamegraph.png)

<img src="docs/images/readme-graph.png" alt="Call graph: SearchV0 → ArraySortHelper.Sort → IntroSort, 9.05 s of 10.02 s" width="340" align="right">

The flame graph and the call graph above are `go tool pprof -http=:` on a 5 second CPU profile of a web API under load: one search endpoint sorts 50,000 products on every request. `list Catalog.SearchV0` then points at the line:

```text
     203ms      9.31s     60:        foreach (var p in products.OrderBy(p => p.Name))
     402ms      705ms     62:            if (p.Name.ToLower().Contains(q.ToLower()))
```

> Status: proof of concept. Windows, Linux and macOS with .NET 10; CI runs an end-to-end test on all of them.

<br clear="right">

## Usage

```bash
dotnet add package DotNetPprof
dotnet add package DotNetPprof.AspNetCore
dotnet add package DotNetPprof.BenchmarkDotNet
```

**Console app** (like `runtime/pprof`): the files are written when the `using` ends.

```csharp
using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz", Allocs = "allocs.pb.gz", Mutex = "mutex.pb.gz", Heap = "heap.pb.gz" });
```

```console
$ go tool pprof -http=: cpu.pb.gz
```

**ASP.NET Core** (like `net/http/pprof`):

```csharp
app.MapPprof(); // protect it in production: RequireAuthorization(), a separate port, ...
```

```console
$ go tool pprof -http=: 'http://127.0.0.1:5000/debug/pprof/profile?seconds=30'
```

| Path | Profile | Default seconds |
|---|---|---|
| `/debug/pprof/profile` | CPU (Linux and macOS, and Windows x64 with `CpuSampler.Os`: every thread, all code, kernel time included; elsewhere threads running managed code) | 30 |
| `/debug/pprof/wall` | Wall clock (also waiting threads) | 30 |
| `/debug/pprof/allocs` | Allocations | 10 |
| `/debug/pprof/mutex` | Lock contention | 10 |
| `/debug/pprof/heap` | Allocations still alive after a full GC at the end (`inuse_space`) | 30 |
| `/debug/pprof/block` | Off-CPU: where threads block and for how long (Linux, also NativeAOT) | 10 |

**BenchmarkDotNet** (like `go test -bench -cpuprofile`):

```csharp
[PprofDiagnoser(Allocs = true)]
public class StringBuild { [Benchmark] public string Concat() { ... } }
```

Files go to `BenchmarkDotNet.Artifacts/pprof/`; compare two benchmarks with `go tool pprof -diff_base a.pb.gz b.pb.gz`.

**NativeAOT**: the same code works. On Linux the CPU profile is sampled by the OS (`perf_event`) under JIT and NativeAOT: the real CPU time, also of code generated at run time (memfd) and native libraries, with an address per instruction. On macOS and Windows x64 dotnet-pprof has samplers of its own for JIT apps, with the same kind of values and without administrator rights. They stop threads of the app for some microseconds. The macOS one is the default there; the Windows one runs only where you ask for it (`CpuSampler = CpuSampler.Os` in `Pprof.Start` or in `MapPprof`'s options; the default on Windows is the runtime's sampler); a function that runs for less than a millisecond right after a `Sleep` or a timer can be far off there (the profile says when that applies: `StartsAtClockTicks`). Elsewhere, or where perf_event is refused, the JIT CPU profile takes its call stacks from the runtime's sampler and its amounts from the CPU time that the OS counted for each thread: the total and every function that runs for milliseconds are right, native code has no frames of its own, and short functions can be misplaced (the profile's comments say so). Details: [docs/native.md](docs/native.md).

## Docs

- [docs/usage.md](docs/usage.md): walkthrough from the code to the flame graph, with GIFs and screenshots, and when to use `perf` instead.
- [docs/examples.md](docs/examples.md): find, fix and check, step by step with videos. Slow code and memory leaks, console and ASP.NET Core.
- [docs/agents.md](docs/agents.md): for coding agents and scripts. Non-interactive commands, and a snippet for `AGENTS.md`.
- [docs/native.md](docs/native.md): the OS CPU samplers (Linux perf_event, Windows, macOS), NativeAOT and generated code.
- [docs/reference.md](docs/reference.md): details of each entry point, how it works, tested environments, all limitations.

## Limitations

- On Windows unless `CpuSampler.Os` is set, where perf_event is refused (a container with Docker's default seccomp profile) and for every BenchmarkDotNet benchmark, the runtime's sampler says where each thread was, and the CPU time that the OS counted for the thread says how much it used. The total is the CPU time of the process, a waiting thread has none, and a function that runs for 300 ms or more at a time is within about 10% of its own CPU time on Linux, Windows and macOS ([measured](docs/native.md#accuracy)). What stays wrong is short code: a function that runs for less than about a millisecond at a time can lose its time to its caller or to the code next to it, and a short call into native code (P/Invoke) can show many times its real share (measured: of two functions of 0.2 and 0.6 ms called in turn, the first kept 0 to 30% of its time; a P/Invoke of 0.03% of a benchmark showed as 7%). That is why the cpu and wall profiles of a benchmark are marked degraded, and so is a profile whose threads' CPU time could not be read. So is one whose thread times could be read only every 40 ms or less often (seen on macOS runners of GitHub, not on an Apple M4). Between those two lies the ordinary case, which is `Ok` and says in the same place that the share of a function is approximate: work in pieces of 1 to 2 ms (a request handler, an async method) was at 0.3 to 1.3 of its CPU time when measured, and with more busy threads than cores at 0.25 to 1.67; the profile says when its threads waited for cores. Native code has no frames of its own there; its time is at the managed frame that called it. On Linux, macOS and Windows x64 (`CpuSampler.Os`) the OS sampler gives the real CPU time of all code, the time in the kernel included. On Linux it has none of these limits; on Windows one is left: a function that runs for less than about 1 ms at a time right after a wait or an `await` was at 0.4 to 1.7 of its CPU time.
- `allocs`, `mutex` and `heap` record for a duration. They are not snapshots, because the runtime does not record them all the time: `heap` shows what grew during the recording, not the whole heap.
- Inlined methods are guessed from the call site, without line numbers. Source lines need the portable PDB next to the DLL (NativeAOT: the `.dbg` file next to the binary). Under JIT the framework's own code has names but no lines, because its PDBs are not on disk.
- Recording costs on Windows (a desktop PC, 32 hardware threads): the CPU profile of the Windows sampler (`CpuSampler.Os`) slowed an app that keeps every core busy by about 9% (the runtime's sampler: 13%), and one that uses half of them by up to 2% (5%). On Linux, measured with [benchmarks/](benchmarks/README.md): cpu, wall and block from the OS sampler slow a CPU-bound app by up to about 3% (wall under NativeAOT: 5.5%), and allocs, mutex and heap took up to 3% of the throughput of a web API. The runtime's sampler costs much more: a wall profile that falls back to it slowed the app by 22% (JIT) and 42% (NativeAOT).
- Call stacks are cut at the kernel's depth limit (`kernel.perf_event_max_stack`, 127 frames by default) and at 100 frames for EventPipe; a cut stack has the root `[truncated]`.
- On Linux and macOS, the OS sampler's call stacks follow frame pointers: native code built without them loses its callers. Under JIT, a caller that the frame-pointer walk skips is put back, except when the call went through a register (virtual, interface, delegate).
- The kernel's own functions are not resolved: kernel time is one `[kernel]` frame. The runtime's native libraries are stripped, so their code shows as `[libcoreclr.so]` or `[libclrjit.so]`. On Windows and macOS every native module shows by its name only, such as `[coreclr.dll]` or `[libcoreclr.dylib]`, and the time in the kernel is at the function that called it.
- Under NativeAOT (Linux), `cpu`, `wall` and `block` work; `allocs`, `mutex` and `heap` are refused at the start, because the .NET 10 AOT runtime records those events without call stacks. `block` needs `kernel.perf_event_paranoid` 1 or lower. On Windows and macOS there is no OS sampler for NativeAOT yet, so `cpu` and `wall` are refused under NativeAOT too.

Details: [docs/reference.md](docs/reference.md#known-limitations), and [docs/native.md](docs/native.md#limitations) for the OS sampler and NativeAOT.
