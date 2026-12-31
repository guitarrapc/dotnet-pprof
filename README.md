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

## Your first profile

You need an app on .NET 10 or later, and one of these to look at the result:

- [Go](https://go.dev/dl/) 1.26 or later, for `go tool pprof` (`winget install GoLang.Go`, `brew install go`). You need no knowledge of Go.
- Or nothing: drop the profile file on <https://www.speedscope.app> in a browser (the file is read in the browser, it is not uploaded), and choose **Left Heavy**.

### Console app

```bash
dotnet add package DotNetPprof
```

Put this at the top of `Program.cs`. The files are written when the program ends.

```csharp
using DotNetPprof;

using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz", Allocs = "allocs.pb.gz", Mutex = "mutex.pb.gz", Heap = "heap.pb.gz" });
```

Run it in Release, as your users do, and open the file:

```console
$ dotnet run -c Release
$ go tool pprof -http=: cpu.pb.gz
```

### ASP.NET Core

```bash
dotnet add package DotNetPprof.AspNetCore
```

```csharp
using DotNetPprof;
// ...
var app = builder.Build();
app.MapPprof(); // protect it in production: RequireAuthorization(), a separate port, ...
```

Start the app, and **send it requests while it records**: an app without requests has nothing to show. Use the address that the app prints (`Now listening on: http://localhost:5123`) in place of `5000`:

```console
$ go tool pprof -http=: "http://localhost:5000/debug/pprof/profile?seconds=30"
```

It says `Fetching profile` for those 30 seconds, and then opens the browser. For `https://localhost`, write `https+insecure://localhost`: Go does not trust the development certificate. Without Go, open `http://localhost:5000/debug/pprof/` in a browser and click `profile`.

### Find the slow function

The flame graph opens first. Every box is a function, and the box under it is what it called. **Wide means slow**: follow the widest boxes down from the top to the last one that is your own code. That is the function to look at.

The same in the terminal: the functions with the most time, their callees included, and then the lines of one of them.

```console
$ go tool pprof -top -cum cpu.pb.gz
$ go tool pprof -list "MyClass.MyMethod" cpu.pb.gz
```

- `-list` takes a part of the name too: `-list CountWords`. A function written directly in `Program.cs` shows as `Program.<<Main>$>g__CountWords|0_1`.
- `-top` without `-cum` shows the time in each function itself. The first entries are often .NET's own, such as `List.Contains`: your code is their caller.
- `[libcoreclr.so]`, `[libclrjit.so]` (`.dylib` on macOS) are .NET itself, for example the JIT that compiles your code in the first seconds.
- On Windows, code that runs for less than a millisecond right after a `Sleep`, a timer or a timed wait can show far too little or too much; the total and everything longer are right, and the profile says when that applies ([limitations](#limitations)).

## Profiles

| Path | Profile | Default seconds |
|---|---|---|
| `/debug/pprof/profile` | CPU (Linux, macOS and Windows x64: every thread, all code, kernel time included; elsewhere threads running managed code) | 30 |
| `/debug/pprof/wall` | Wall clock (also waiting threads) | 30 |
| `/debug/pprof/allocs` | Allocations | 10 |
| `/debug/pprof/mutex` | Lock contention | 10 |
| `/debug/pprof/heap` | Allocations still alive after a full GC at the end (`inuse_space`) | 30 |
| `/debug/pprof/block` | Off-CPU: where threads block and for how long (Linux, also NativeAOT) | 10 |

**NativeAOT** (Linux): the same code works for `Cpu`, `Wall` and `Block`; leave the other profiles out, they are refused. On Linux the CPU profile is sampled by the OS (`perf_event`) under JIT and NativeAOT: the real CPU time, also of code generated at run time (memfd) and native libraries, with an address per instruction. On macOS dotnet-pprof has a sampler of its own for JIT apps (Apple silicon and Intel), with the same kind of values and without administrator rights: it stops the threads that are on a CPU for some microseconds, about every millisecond. Elsewhere, or where perf_event is refused, the JIT CPU profile takes its call stacks from the runtime's sampler and its amounts from the CPU time that the OS counted for each thread: the total and long-running functions are right, and the order of short functions is only a guide ([limitations](#limitations)), and native code has no frames of its own. Details: [docs/native.md](docs/native.md).

## Docs

- [docs/usage.md](docs/usage.md): walkthrough from the code to the flame graph, with GIFs and screenshots, and when to use `perf` instead.
- [docs/examples.md](docs/examples.md): find, fix and check, step by step with videos. Slow code and memory leaks, console and ASP.NET Core.
- [docs/docker.md](docs/docker.md): the one setting for an accurate cpu profile in Docker, with a sample to run.
- [docs/agents.md](docs/agents.md): for coding agents and scripts. Non-interactive commands, and a snippet for `AGENTS.md`.
- [docs/native.md](docs/native.md): the OS CPU samplers (Linux perf_event, macOS, Windows), NativeAOT and generated code.
- [docs/reference.md](docs/reference.md): details of each entry point, how it works, tested environments, all limitations.

## Limitations

- **Where the OS sampler cannot run (perf_event refused, as in a container with Docker's default seccomp profile; Windows arm64), a cpu profile is right about long-running code only.** Trust the total, the CPU time of each thread (a waiting thread has none), and functions that run for 300 ms or more at a stretch, callees included (within about 15%, [measured](docs/native.md#accuracy)). **The rest is only a guide, the top entry too: a cheap call that runs often can show the time of the code around it.** One `lock` that nobody waited for, taken for every 1 µs of work, had 97% of the profile. Before you change code, time it with a `Stopwatch` in a run without the profiler, and take the `Stopwatch` out again: it spoils the next profile too. The profile says this itself, and it says `as a rough guide only` when that recording was worse (for example when the CPU time of the threads could not be read): then do not trust the total either. Native code has no frames of its own there; its time is at the managed frame that called it. The wall profile on Windows and macOS comes from the same sampler: waits and functions that last 300 ms or more at a stretch are right, very short waits can be missing, and the rest is a guide. On Linux, macOS and Windows x64 the cpu profile comes from the OS sampler: the real CPU time of all code, the time in the kernel included, with none of these limits.
- `allocs`, `mutex` and `heap` record for a duration. They are not snapshots, because the runtime does not record them all the time: `heap` shows what grew during the recording, not the whole heap.
- A method that the JIT inlined has no frame: its time is in its caller. Source lines need the portable PDB next to the DLL (NativeAOT: the `.dbg` file next to the binary). Under JIT the framework's own code has names but no lines, because its PDBs are not on disk.
- Recording costs, measured on Linux with [benchmarks/](benchmarks/README.md): cpu, wall and block from the OS sampler slow a CPU-bound app by up to about 3% (wall under NativeAOT: 5.5%), and allocs, mutex and heap took up to 3% of the throughput of a web API. The runtime's sampler costs much more: a wall profile that falls back to it slowed the app by 22% (JIT) and 42% (NativeAOT). On Windows (a desktop PC, 32 hardware threads), the cpu profile slowed an app that keeps every core busy by 8 to 12%, and one that uses half of them by up to 2%.
- Call stacks are cut at the kernel's depth limit (`kernel.perf_event_max_stack`, 127 frames by default) and at 100 frames for EventPipe; a cut stack has the root `[truncated]`.
- On Linux and macOS, the OS sampler's call stacks follow frame pointers: native code built without them loses its callers. Under JIT, a caller that the frame-pointer walk skips is put back, except when the call went through a register (virtual, interface, delegate).
- The kernel's own functions are not resolved: kernel time is one `[kernel]` frame. The runtime's native libraries are stripped, so their code shows as `[libcoreclr.so]` or `[libclrjit.so]`. On macOS every native library shows by its name only, such as `[libcoreclr.dylib]`, and the time in the kernel is at the function that called it; so it is on Windows (`[coreclr.dll]`).
- Under NativeAOT (Linux), `cpu`, `wall` and `block` work; `allocs`, `mutex` and `heap` are refused at the start, because the .NET 10 AOT runtime records those events without call stacks. `block` needs `kernel.perf_event_paranoid` 1 or lower. On Windows and macOS there is no OS sampler for NativeAOT yet, so `cpu` and `wall` are refused under NativeAOT too.

Details: [docs/reference.md](docs/reference.md#known-limitations), and [docs/native.md](docs/native.md#limitations) for the OS sampler and NativeAOT.
