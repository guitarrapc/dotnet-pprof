# Reference

Details behind the [README](../README.md): how each entry point behaves, what is in a profile, how it works, where it was tested and what it cannot do yet.

## Console app (like runtime/pprof)

```csharp
// Go: pprof.StartCPUProfile(f); defer pprof.StopCPUProfile()
using var _ = Pprof.StartCpuProfile("cpu.pb.gz");

// Several profiles from one recording (like github.com/pkg/profile)
using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz", Allocs = "allocs.pb.gz", Mutex = "mutex.pb.gz", Heap = "heap.pb.gz" });
```

```powershell
go tool pprof -http=: cpu.pb.gz
```

- The files are written on `Dispose` (the end of `Main`). `Pprof.Stop()` stops the profile explicitly.
- When `Dispose` does not run, for example after `Environment.Exit`, the files are still written on `ProcessExit`, and an exit while `StopAsync` runs waits for its files. Go has no such safety net: `os.Exit` skips `defer`. At that point the diagnostics port is already closed and no rundown is possible, so the header shows `WARNING ... without rundown`. The exit code stays the one given to `Environment.Exit`, also when `Main` disposes the profile and returns while the files are written. One case is the runtime's own: while any EventPipe session runs (`dotnet-trace` too), `Environment.Exit` takes about 100 ms before it raises `ProcessExit`, and a `Main` that returns an `int` in that time, without a `Stop` or `Dispose`, sets the exit code to it. In our tests the method names were still resolved, but the end of the recording can be missing.
- Ctrl+C (`SIGINT`) and `SIGTERM` write the files too: the recording ends at the signal, stderr names the files, and the process then ends as it does without the profiler (the same exit code). A second signal does not wait for the files (on Windows the process ends once they are written). An app that cancels the signal to shut down by itself (`Console.CancelKeyPress` with `e.Cancel = true`, `PosixSignalRegistration`, the generic host and ASP.NET Core) still does so. What the profile holds depends on the order: .NET calls the handler registered last first. When the app's handler was registered after the first `Pprof.Start` of the process, its shutdown starts at once, and the recording goes on through it, until `Dispose` or the exit. When it was registered before, the profiler's handler runs first and cannot know that the signal will be cancelled: the recording ends at the signal, the files are written, and only then does the app's shutdown start (about a second later for a small app). So call `Pprof.Start` before you register handlers, and before the host starts, to record the shutdown too. An app that sees the signal without cancelling it runs on until the files are written, and still ends by the signal. `SIGKILL`, closing the terminal (`SIGHUP`), `SIGQUIT`, `Environment.FailFast` and a crash in native code leave no files. None of this needs the thread pool: with all its threads blocked, a stop, an exit and a signal write the files too. Nor does a stderr that nobody reads keep a stop or an exit waiting: the messages get about a second, and the result of `Stop` has the same information.
- `Stop`, `Dispose` and `DisposeAsync` never throw, also from a UI thread (a single-threaded `SynchronizationContext`), and never change the exit code. When one profile cannot be made or written, the others are still written. A profile is written to a temporary file next to its path and then moved there, so a failed write leaves no partial file. (A device such as `/dev/stdout` is written to, never replaced or deleted.) For a failed profile, an older file at its path is deleted, so it is not taken for this recording. This is on purpose (DP-NO-SILENT-ERROR): a file at the path always means "this recording", and a script or a `-diff_base` that only looks at the path cannot compare an old profile without knowing it. It matches Go, where `os.Create` empties the file before `pprof.StartCPUProfile` begins. To keep the last good profile, write each recording to a new path (a time stamp in the name) or copy the file away after a successful `Stop`. The OS can refuse that too (on Windows, while another process has the file open); then `PprofOutput.StaleFileError` says so and stderr names the file. So judge a recording by the result of `Stop` / `StopAsync`, not by whether the file exists. Relative paths are made absolute when the profile starts, so a later change of the current directory does not move them (`PprofOutput.Path` is the full path). Each failure is reported on stderr and in the result:

```csharp
var result = session.Stop();
foreach (var o in result.Outputs)
    if (!o.Written) Console.WriteLine($"{o.Kind} {o.Path}: {o.Error!.Message}");
// o.StaleFileError: not written, and an older file at o.Path could not be deleted (it is not from this recording)
```

- Each profile needs its own file. `Pprof.Start` throws `ArgumentException` when two paths are one file, also through a symbolic link or a junction to a directory. What shows only when the files are written (a directory linked during the recording, a mount) fails the second profile (`PprofOutput.Error`), and the first one stays.
- The files belong to the recording until they are written: a `Pprof.Start` before that throws `ProfilerBusyException`, as while it records. So a later recording to the same path is never replaced, or deleted as stale, by an older one that is still writing. When `Stop` returns, the next one can start.
- `Duration` (the profile's and `Quality.Duration`) is the time from when `Pprof.Start` returns to when the stop is asked for, on a monotonic clock. The samplers run a little longer on both sides (starting the others, the runtime's rundown at the end, 50 to 500 ms): what they record there is the profiler's work and is left out of the values. The heap profile's full GC runs after that end.
- Each output also says how far its profile can be trusted (`PprofOutput.Quality`, the same as the profile's comments, `go tool pprof -comments`): who recorded it (`Source`: `Os` or `Runtime`), `Duration`, `Samples`, `LossRatio` (the share of the records the kernel dropped, or of the events the runtime dropped; `null` where it is not known, after a process exit, which does not mean nothing was lost; what was dropped before the start or after the stop is not counted, except for `heap`, which also needs the events of the full GC after the stop), `UnnamedRatio` (the share of the frames without a function name) and `Issues`, each with a `Kind` and a `Message` that gives the fix. `Level` is `Degraded` when an issue makes values approximate or samples missing: a cpu profile from the runtime's sampler whose threads' CPU time the OS could not give for more than 5 % of it, one whose thread times could be read only every 40 ms or less often (seen on macOS runners of GitHub, not on an Apple M4), one from the macOS sampler that looked at the threads only every 3 ms or less often (hundreds of threads, or a slow virtual machine), a cpu profile from the Windows or macOS sampler with more than 10 % of the CPU time in threads that it did not sample (`ThreadsNotSampled`), or any cpu or wall profile of a BenchmarkDotNet benchmark (`RuntimeSampler` with `Degrades`: the share of a function, the top entry included, can be far from the time it used), the runtime's sampler because the OS one could not run (`SamplerFallback`, with the reason and the fix), the kernel throttled the sampling (`Throttled`: samples missing, how many unknown; an event profile is refused for it), records lost (`RecordsLost`; an OS-sampled profile is refused above 1 %, and `Error` is a `ProfileDataLostException` whose `Quality` has the numbers), threads not followed, sampling stopped early, no rundown, no full GC for heap (or not the one at the end), lock waits that gave up without the runtime recording it (`LockWaitsWithoutEnd`). Missing detail with right values is not a degradation: a cpu profile from the runtime's sampler whose amounts are the OS's CPU time per thread, and a wall profile from it (`RuntimeSampler` without `Degrades`: the total and each thread's time are the OS's, the share of a function is approximate where code runs for a few milliseconds or less at a time; the usual case on Windows arm64), cut stacks (`StacksTruncated`), the kernel measured but not sampled (`KernelNotSampled`, `kernel.perf_event_paranoid` 2), smaller ring buffers (`BufferReduced`), no source lines, lock waits that go on after the stop (`LockWaitsUnfinished`), the process may not read its own memory (`CodeNotReadable`: process_vm_readv refused, so no code for `-disasm`), that code could not be written to `CodeDirectory` (`CodeNotSaved`), frames without a function name (`NamesMissing`: under JIT most frames of an OS-sampled profile can be the runtime's own, which has no symbols installed). Missing names do degrade a profile when the runtime dropped the events that name the methods: different methods are then one frame `?`. A degraded profile is written and also reported on stderr in one line. The 1 % limit cannot be raised; a stricter check reads `LossRatio`. Use it to keep a degraded profile out of an A/B comparison (`-diff_base`), or out of what a periodic profile keeps. For the runtime's profiles (`allocs`, `mutex`, `heap`, the runtime sampler) `LossRatio` is one number for the whole recording: the trace says how many events were dropped, not which ones, so the kinds recorded together share it, and they are written whatever it is. It is a lower bound, because a thread whose events were all dropped is not in the trace: 0 means that no loss was seen. Such a thread needs the runtime's 256 MB buffer to be full, and each thread that writes events takes at least 100 KB of it, so it can happen with thousands of threads allocating or contending at once:

```csharp
var result = session.Stop();
if (!result.AllOk)                      // every profile written and Level Ok
    foreach (var o in result.Outputs)
        foreach (var issue in o.Quality?.Issues.Where(i => i.Degrades) ?? [])
            Console.Error.WriteLine($"{o.Kind}: {issue.Kind}: {issue.Message}");
```

Sample: [samples/ConsoleSample](../samples/ConsoleSample/Program.cs)

## Web (like net/http/pprof)

```csharp
app.MapPprof(); // Protect it in production: RequireAuthorization(), a separate port, ...
```

```powershell
go tool pprof -http=: http://127.0.0.1:5199/debug/pprof/profile?seconds=30
```

| Path | Content | Source | Default seconds |
|---|---|---|---|
| `/debug/pprof/profile` | CPU. Linux and macOS, and Windows x64 with `CpuSampler.Os`: every thread, all code, kernel time included. Elsewhere: the stacks of the runtime's sampler with the CPU time that the OS counted per thread | Linux perf_event task clock (1 ms); macOS: the threads on a CPU, looked at about every 1 ms; Windows x64: the threads on a CPU, looked at some hundred times a second; elsewhere SampleProfiler (1 ms) and the OS's thread times (20 ms) | 30 |
| `/debug/pprof/wall` | Wall clock (also waiting threads) | Linux: OS on-CPU samples + context switches; elsewhere, or where switches are refused: SampleProfiler (1 ms) | 30 |
| `/debug/pprof/allocs` | Allocations (the type is added as the leaf frame `[alloc] TypeName`) | GC AllocationSampled (randomized, about every 100 KB): `alloc_objects` and `alloc_space` are unbiased estimates of the objects and bytes | 10 |
| `/debug/pprof/mutex` | Lock contention (count and wait time) | Contention Start/Stop | 10 |
| `/debug/pprof/heap` | Live heap: allocations of the recording still alive after a full GC at its end (`inuse_space`, like Go's heap profile) | AllocationSampled + GC survival and movement events | 30 |
| `/debug/pprof/block` | Off-CPU (like Go's block profile): where threads leave the CPU without being preempted, and for how long. Linux only, the same under JIT and NativeAOT | perf_event context switches (`kernel.perf_event_paranoid` 1 or lower) | 10 |

`seconds` may be 1 to 600. To limit what a request may cost the app, pass options:

```csharp
app.MapPprof(o =>
{
    o.MaxDuration = TimeSpan.FromSeconds(30);                              // 1 s to 600 s (the default)
    o.Profiles = PprofEndpointProfiles.All & ~PprofEndpointProfiles.Heap;  // no full GC on request
});
```

The index page (`/debug/pprof`, or the prefix given to `MapPprof`) links to the profiles relative to its own address, so it works with a prefix and a `PathBase`, with or without a slash at the end.

A longer `seconds` gets 400 with the limit (`server response: 400 Bad Request - seconds must be between 1 and 30`, like Go's answer to a duration over the server's `WriteTimeout`), and a default length (30 s, 10 s) is cut to it. A profile left out is not mapped (404) and not on the index page; `/profile?mode=wall` gets 404 when `Wall` is left out. The memory a recording takes (the conversion's peak, see [benchmarks](../benchmarks/README.md)) is not limited here: a cut trace would make wrong values (DP-ACCURATE). Keep the duration short where memory is tight.

Only one profile runs at a time. A second request gets 409. A request whose client goes away while it records is discarded: the recording stops, and no profile is made from it (no full GC for `heap`, no conversion), so the next request can start at once. When the diagnostics port is not available, the endpoints return 503 with the reason. Errors are plain text with the `X-Go-Pprof` header, like Go's, so `go tool pprof` prints the reason (`server response: 409 Conflict - profiling is already in use`).

The response headers wait for the profile. A profile that cannot be made then gets an error status with its reason, which `go tool pprof` prints. That covers a profile refused at the start (`409` busy, `503` unavailable) and one refused at the stop (`500`, for example a block profile whose records the kernel dropped). `go tool pprof` waits at most 1.5 x `seconds` + 5 s for the headers, and then as long as the body takes (measured with Go 1.24). Only a stop that would run past that wait gets the headers first, 1 s before the limit, as `200`. A failure after that can only cut the connection, and the reason is in the app's log. A profile that is made carries its quality in the header `X-Dotnet-Pprof-Quality` (for example `degraded; issues=RuntimeSampler,SamplerFallback; source=runtime`, `ok; source=os; lost=0%`, or `ok; notes=RuntimeSampler; source=runtime` for a profile that is right in what it covers and has an issue that says what it does not cover; `go tool pprof` ignores it, `curl -D -` shows it), and a degraded one is logged as a warning with the issues. Every `200` has the header. Where the headers went out before the profile was made (above), its quality is not known yet and the header says `unknown; reason=headers-sent-first`: treat that as "not ok" in a script, or read the profile's comments (`go tool pprof -comments`), which have the issues in every case. BenchmarkDotNet's `PprofDiagnoser` lists each profile with its quality after the run (`allocs [ok, runtime, 1674 samples, 2.0 s]`, `ok, note <issue kinds>` when it has such an issue), and a degraded one with `DEGRADED (<issue kinds>)` and the messages, each message once for the profiles that share it. Its cpu and wall profiles are always `DEGRADED (RuntimeSampler)`: see below.

Sample: [samples/SampleApp](../samples/SampleApp/Program.cs)

## Benchmarks (like go test -bench -cpuprofile)

```csharp
[PprofDiagnoser(Allocs = true)]   // Cpu only by default. Wall and Mutex are available too.
public class StringBuild { [Benchmark] public string Concat() { ... } }
```

```powershell
dotnet run -c Release -- --filter *
go tool pprof -http=: BenchmarkDotNet.Artifacts/pprof/StringBuild.Concat-N-1000.cpu.pb.gz
go tool pprof -diff_base Concat.allocs.pb.gz Builder.allocs.pb.gz   # compare two benchmarks
```

- The files go to `BenchmarkDotNet.Artifacts/pprof/{Type}.{Method}-{Params}.{kind}.pb.gz`. When the same benchmark runs in several jobs (runtimes, configurations), the job id is added: `{Type}.{Method}-{Params}-{Job}.{kind}.pb.gz`. A name that does not tell the benchmark gets a short hash of its full name and parameters: `{Type}.{Method}-1767aa98.{kind}.pb.gz`. It always does, whatever else runs, where another benchmark class of the assembly has the same class name, for a generic class, for a parameter that BenchmarkDotNet shortens (`Text-xxxxx(...)xxxxx [61]`) and for a name too long for a file. When names differ only in case or in characters a file name cannot hold, the ones that clash in the run get it. The hash is the same on every run, so `-diff_base` against an earlier run still finds it, and the comments of the profile (`go tool pprof -comments`) name the benchmark. A parameter whose text differs from run to run (a random or generated value) gives another name each time. At the end of the run, the `go tool pprof` command for each file is printed.
- **The cpu and wall profiles of a benchmark are approximate, and listed as `DEGRADED (RuntimeSampler)`.** The benchmark runs in another process, which the OS sampler cannot record, so the runtime's sampler takes the samples. The amounts of the cpu profile are the CPU time that the OS counted per thread, but a benchmark is made of short functions, and those are what this sampler places badly: in a benchmark whose P/Invoke took 0.03 % of the time by BenchmarkDotNet's own numbers, the cpu profile gave it 7 %. Use them to see what a benchmark calls, and confirm a hot spot with a benchmark of its own before acting on it. The allocs and mutex profiles are not sampled this way and are not affected.
- Only the actual workload iterations are recorded. JIT, pilot and warmup are not.
- Profiling uses an extra run (`RunMode.ExtraRun`), so the measured results do not include the EventPipe overhead.
- One profile that cannot be made or written does not take the others with it. Its reason is printed at the end of the run, and a file of an earlier run at its path is deleted, as `Pprof.Start` does.
- Values are totals over all actual iterations, not per operation (Go's `-memprofile` also gives totals).

Sample: [samples/Benchmarks](../samples/Benchmarks/Program.cs)

## NativeAOT and the OS CPU sampler (Linux)

The same `Pprof.Start` and `MapPprof` work under NativeAOT. There the CPU profile is sampled by the OS with `perf_event_open`, the wall profile from the OS too (on-CPU samples and context switches), or where context switches are refused from the SampleProfiler, read with dotnet-pprof's own nettrace reader. `allocs`, `mutex` and `heap` are refused at the start (`ProfilerUnavailableException`, 503 on the endpoints): the .NET 10 AOT runtime records those events without call stacks. Under JIT on Linux the CPU profile comes from the OS sampler too (the default `CpuSampler.Auto`); where it cannot run, from the runtime's SampleProfiler with the OS's CPU time per thread, and `Degraded` (`SamplerFallback`) with the reason and the fix.

```csharp
using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz" });                              // Linux: perf_event (JIT and NativeAOT)
using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz", CpuSampler = CpuSampler.Os });  // fail instead of falling back
using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz", CodeDirectory = "code" });       // save JIT and memfd code for -disasm (Linux)
using var _ = Pprof.Start(new() { Event = new() { Name = "dTLB-load-misses", Path = "tlb.pb.gz" } }); // where an event happens (Linux)
```

With the OS sampler, AOT-compiled methods, code generated at run time (memfd) and native libraries all show up, and every frame keeps its address (`go tool pprof -addresses`). See [native.md](native.md).

Sample: [samples/NativeAotSample](../samples/NativeAotSample/Program.cs)

## Labels and comments

- Labels, to filter with `-tagfocus`:
  - Profiles from the OS sampler (cpu, wall, block, event on Linux; cpu on macOS and Windows x64): `thread` (thread id) and `thread_name`; wall also has `thread_state` (`running` / `off-cpu`).
  - cpu from the runtime's sampler under JIT: `thread`. wall from it: `thread` and `thread_state` (`Managed` / `External`). The wall fallback under NativeAOT has `thread` and `thread_name`.
  - mutex: `contention` on the lock waits without a recorded end (`unfinished`, `end-unknown`; see [Known limitations](#known-limitations)). A finished wait has none.
  - allocs and heap have no labels.
- Each profile has comments that say how it was recorded. Profiles from the OS sampler have the number of samples and of lost records (`dotnet-pprof native: samples=... lost=...`). EventPipe profiles have the recording and conversion times (`dotnet-pprof timings: ...`), the runtime's wall profile also the number of thread samples per state, and its cpu profile the CPU time it has, how much of it is at `[cpu time without a sample]`, and how many times the CPU time was read (`dotnet-pprof cpu: ...`). `go tool pprof -top` shows them in its header.

## How it works

There are two sources, and one recording can use both:

- **The OS sampler** (Linux: cpu, wall, block and event): `perf_event_open` on the process's own threads, read from ring buffers in memory. Names come from ELF symbols, and under JIT from the runtime's jitdump. See [native.md](native.md#how-it-works).
- **The Windows sampler** (Windows x64 under JIT: cpu, only with `CpuSampler.Os`; the default there is the runtime's sampler): the threads that are on a CPU are stopped for some microseconds, some hundred times a second for the whole process, and their stacks copied. It only waits for a timer, so it looks at the ticks of the system clock: where threads of the app begin to run at those same ticks (after a `Sleep`, a timer, a wait with a timeout), a function that runs for less than a millisecond right after the wait can show far too little or too much, and the profile has the issue `StartsAtClockTicks` (not `Degraded`: longer functions and the total are right). Names come from the runtime's method events. See [native.md](native.md#how-it-works-on-windows).
- **The macOS sampler** (Apple silicon and Intel under JIT: cpu): the threads that are on a CPU are stopped for some microseconds about every millisecond, at random times, and their frame pointers followed. Names come from the runtime's jitdump, as on Linux. See [native.md](native.md#how-it-works-on-macos).
- **EventPipe** (allocs, mutex and heap, and cpu and wall where the OS sampler cannot run):
  1. Start an EventPipe session on the current process (or on the benchmark process), with rundown, over its diagnostics port: with `DiagnosticsClient` on Windows and for the benchmark process, and over a blocking socket of its own for the current process on Linux and macOS, because `DiagnosticsClient` can hang there while every thread of the pool is blocked.
  2. Write the nettrace to a temporary file, and resolve stacks and symbols with TraceEvent's `TraceLog`. (The wall fallback under NativeAOT uses dotnet-pprof's own reader.)

Under JIT, OS-sampled profiles also run a small EventPipe session for the source lines of JIT code. Both sources are converted to profile.proto with a small protobuf writer (no extra dependency).

## Tested environments

| Environment | Result |
|---|---|
| Console app (Windows, Linux) | `Pprof.Start` wrote cpu / allocs / mutex and they opened. With `Environment.Exit(3)` the three files were still written and the exit code stayed 3 |
| Web, Windows 11 / .NET 10 (Debug, Release) | profile / allocs / mutex opened directly with `go tool pprof <URL>`. A concurrent request got 409 |
| Web, Linux container (aspnet:10.0, non-root user `app`) | Same as above. For a 5 second profile, the conversion took 0.2 to 0.3 seconds |
| Linux + `--read-only --tmpfs /tmp` | Works |
| Linux + `--read-only` (read-only /tmp) | 503: the diagnostics socket cannot be created in /tmp |
| `DOTNET_EnableDiagnostics=0` | 503 with the reason |
| BenchmarkDotNet 0.15.8 (Windows) | 2 benchmarks x cpu / allocs gave 4 files; `-diff_base` compared them |
| macOS, Apple silicon and Intel (GitHub Actions `macos-latest`, `macos-15-intel`) | Console (also with `Environment.Exit`) and web cpu / allocs / mutex opened with `go tool pprof`. Same behavior as Linux: the diagnostics socket is created in `$TMPDIR` |

Run the same end-to-end check locally (needs the .NET 10 SDK and Go; on Windows use Git Bash):

```bash
./scripts/smoke.sh
```

```powershell
docker build -t dotnet-pprof-sample .
docker run --rm -p 5199:8080 dotnet-pprof-sample
```

From Windows, use `127.0.0.1` and not `localhost` to reach a Docker Desktop container: `localhost` tries IPv6 (::1) first and waits about 21 seconds.

## Known limitations

- `allocs`, `mutex` and `heap` record for a given duration. Unlike Go, they are not snapshots, because the runtime does not record them all the time. `heap` therefore shows what was allocated during the recording and is still alive at its end (the growth of a leak), not the whole heap; it ends with a full blocking GC. See [About the heap profile](examples.md#about-the-heap-profile).
- `mutex` counts each lock wait for its time inside the recording. A wait that goes on after the stop counts until then (label `contention=unfinished`). A wait that **began before the recording is not seen**, however long it is: the runtime writes no events for it. `wall` shows such a thread where the runtime samples it (Windows, macOS, or where the OS sampler is refused). `Lock.TryEnter` with a timeout writes no event when it gives up (`Monitor.TryEnter` does), so such a wait counts with no delay, with the label `contention=end-unknown`, and the profile is `Degraded`. A thread that `Thread.Interrupt` takes out of a wait leaves no event either, and counts as unfinished.
- On Linux and macOS, and on Windows x64 with `CpuSampler.Os`, the CPU profile is the real CPU time of all code (the OS sampler, see [native.md](native.md)). With the Windows sampler a function that runs for less than about 1 ms at a time right after a `Sleep` or a timer can be far off (0.1 to 1.4, with the issue `StartsAtClockTicks`, [measured](native.md#accuracy)). On Windows without `CpuSampler.Os`, and where perf_event is refused, the stacks come from the runtime's sampler and the amounts from the CPU time that the OS counted for each thread, read about every 20 ms ([how, and measured](native.md#accuracy)). The total is the process's CPU time, a thread that waits has none, and time in native code is at the managed frame that called it, on every OS. **The share of a function is approximate where code runs for a few milliseconds or less at a time** (measured 0.3 to 1.3 for pieces of 1 to 2 ms; [table](native.md#accuracy)); a function under a millisecond can be far off, and so can a short P/Invoke: the runtime samples a thread only where it can stop it. Measured with .NET 10: of two functions of 0.2 and 0.6 ms called in turn, the first kept 0 to 30 % of its CPU time (Linux, Windows, macOS), and a P/Invoke of 0.03 % of a benchmark showed as 7 %. The profile says this in its comments and is not degraded for it; time such code itself before acting on it. The wall profile from this sampler has the same limit. The profile is `Degraded` (`APPROXIMATE cpu`) where the OS's CPU time could not be read for more than 5 % of it (then a waiting thread can show as busy and the total can be too high), and where it could be read only every 40 ms or less often (seen on macOS runners of GitHub: work in short pieces between waits is then placed badly). With more busy threads than cores the profile says so and stays `Ok`: the total and each thread's time are right, work in pieces of 1 to 2 ms was at 0.25 to 1.67 of its CPU time when measured. CPU time of the runtime's own JIT and GC threads is at `[cpu time without a sample]`.
- **Inlined methods are guessed, without lines**: the runtime does not report inlining in stacks. When a caller's statement does not call the next frame itself and calls nothing but one method of its own module, dotnet-pprof shows that method as an inlined frame (`(inline)` in pprof), with its time but no line numbers. Inlined framework methods (for example `List.Add`) stay in their caller, and so does code inlined into a generated method without IL to read: a minimal API handler and what it calls can end up in `dynamicClass.lambda_method7`. See [the note in examples.md](examples.md#why-methodimplmethodimploptionsnoinlining-in-the-sample).
- Source lines (`list`, source view) need the app's portable PDB next to its DLL (the SDK default), or under NativeAOT the `.dbg` file next to the binary (DWARF). Without them, profiles are function level.
- `heap` shows where live objects were allocated, not who holds them (the retention graph); use `dotnet-gcdump` for that. `goroutine` (async stacks) is not implemented.
- EventPipe adds overhead while recording, and the conversion uses a temporary file and memory. On a web API under load, allocs, mutex and heap took up to 3% of the throughput while recording, and their stop took 0.6 to 1.1 s for a 10 s recording; the OS-sampled profiles are measured there too (see [benchmarks/](../benchmarks/README.md)).
- Requires the diagnostics port (`DOTNET_EnableDiagnostics` not 0) and a writable temp directory. Two cases work without the port: the OS-sampled profiles under NativeAOT, and under JIT when the app starts with `DOTNET_PerfMapEnabled=1` (see [Permissions](native.md#permissions)). On macOS and Linux the runtime creates its diagnostics socket in `$TMPDIR` (or `/tmp`); the app and dotnet-pprof run in the same process, so they always agree on it.
