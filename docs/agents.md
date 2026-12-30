# For coding agents: profile, fix, check

This page is for LLM coding agents (and people who script) that use dotnet-pprof to find and fix a performance problem. Everything here is a non-interactive command with text output. For the same loop explained step by step with videos, see [examples.md](examples.md).

You can copy the [snippet at the end](#snippet-for-agentsmd-or-claudemd) into your repository's `AGENTS.md` or `CLAUDE.md`.

## 1. Get a profile

Console app or test harness: wrap the code to measure. The files are written when the `using` ends.

```csharp
using DotNetPprof;

using (Pprof.Start(new() { Cpu = "out/cpu.pb.gz", Allocs = "out/allocs.pb.gz", Heap = "out/heap.pb.gz" }))
{
    RunTheWork();
}
```

ASP.NET Core: `app.MapPprof();` once, then fetch from the running app while it has load. Save the profile with `-proto` so that every later command reads the same data:

```console
$ go tool pprof -proto 'http://127.0.0.1:5000/debug/pprof/profile?seconds=10' > cpu.pb.gz
$ go tool pprof -proto 'http://127.0.0.1:5000/debug/pprof/heap?seconds=30'    > heap.pb.gz
$ go tool pprof -proto 'http://127.0.0.1:5000/debug/pprof/allocs?seconds=10'  > allocs.pb.gz
$ go tool pprof -proto 'http://127.0.0.1:5000/debug/pprof/mutex?seconds=10'   > mutex.pb.gz
```

The app must be busy with the work you want to measure while the profile records: start the load first (a loop of `curl`, a load tool, the test), then fetch. The CPU profile of an idle app is almost empty, and its wall profile is all thread pool waits.

## 2. Read it: top, then peek, then list

```console
$ go tool pprof -top -nodecount=15 cpu.pb.gz          # where the time is spent (flat = in the function itself)
$ go tool pprof -top -cum -nodecount=25 cpu.pb.gz     # which callers it is spent under
$ go tool pprof -peek 'Catalog\.Search' cpu.pb.gz     # callers and callees of one function
$ go tool pprof -list 'Catalog\.Search' cpu.pb.gz     # time per source line: the line to fix
```

- Function names are `Namespace.Type.Method`, without parameters: `Catalog.Search`, `Job..ctor`, `Program.<Main>$`. `-list`, `-peek`, `-focus` and `-hide` take regular expressions: escape the dots if you need an exact match.
- Read the comments printed at the top (`dotnet-pprof: ...`). They say what the numbers mean for this profile type.
- In a web app, framework frames (Kestrel, routing, the thread pool) are in every stack. Keep your own code with `-focus`, or drop framework callees with `-hide`:

```console
$ go tool pprof -top -cum -focus='^MyApp\.' cpu.pb.gz
$ go tool pprof -top -hide='^(Microsoft|System\.Threading)\.' cpu.pb.gz
```

### What each profile type contains

| File | Sample types | Meaning |
| --- | --- | --- |
| `cpu` (`/profile`) | `samples`, `cpu` | Linux, macOS and Windows x64: every thread's CPU time, sampled every 1 ms (Linux), looked at about every 1 ms (macOS) or some hundred times a second for the whole process (Windows), native code and the kernel (Linux: `[kernel]`; elsewhere: at the function that entered it) included. Where perf_event is refused, and on Windows arm64: the runtime's sampler for the stacks, the OS's CPU time per thread for the amounts. The comments of such a profile have a line `How to read this cpu profile:`; read it first. `trust the total, …`: the total, the time per thread and functions that run for 300 ms or more at a stretch are right; **the rest is only a guide, the top entry too** (a `lock` or clock read that runs often shows the time of the code around it). `as a rough guide only`: the CPU time could not be corrected for all of it, so **the total and the time per thread can be wrong too** (a waiting thread can show as busy): draw no conclusion from it, record again. Before changing code, confirm it with a timer in a run without the profiler, then remove the timer. `[cpu time without a sample]` is CPU time of threads the runtime did not sample (its JIT and GC threads), or on macOS and Windows of threads that ended before a sample. |
| `wall` | `samples`, `wall` | Elapsed time of the threads, running or waiting. Linux: from the OS, native threads too. Elsewhere managed threads only, from the runtime's sampler: waits and functions that last 300 ms or more at a stretch are right, a wait of a millisecond or two can be missing, and the order of shorter functions is only a guide. When its comments say `How to read this wall profile: as a rough guide only`, time is missing from long ones too: record again. |
| `allocs` | `alloc_objects`, `alloc_space` | About one sample per 100 KB allocated during the recording. Where garbage comes from. |
| `heap` | `inuse_space` (default), `inuse_objects`, `alloc_*` | Allocations of the recording **still alive after a full GC at its end**, with where they were allocated. Not the whole heap (unlike Go): what grows during the window. Record long enough for the leak to show (30 s). |
| `mutex` | `contentions`, `delay` | Lock contention: how long threads waited, at the stack that waited. A wait still going on at the stop counts until then (label `contention=unfinished`); one that began before the recording is not seen. |
| `block` | `contentions`, `delay` | Linux: every wait (locks, I/O, sleeps, idle threads), at the stack that left the CPU. Works under NativeAOT, where `mutex` does not. |

## 3. Things that look wrong but are not

- **A method you expected is missing**: the JIT inlined it into its caller, and the runtime does not report that. Its time is in the caller: look there with `-peek`, or `-list` the caller. Add `[MethodImpl(MethodImplOptions.NoInlining)]` to the method while you investigate to see it on its own.
- **`?` or `Module!?`**: code without a name (native code, stubs). Usually small.
- **`-list` prints no lines for a function, but it has time**: no PDB next to the DLL, or the time is in code the JIT did not map to a line (prolog, epilog, inlined code). The function's total is still right.
- **`-list` says `could not find file`**: the profile has absolute paths from the machine that recorded it. Add `-source_path=<your checkout> -trim_path=<path prefix in the profile>`.
- **`System.Threading.LowLevelLifoSemaphore.Wait`, `WaitHandle.Wait`** at the top of a `wall` or `block` profile: idle thread pool threads. They are normal there; hide them with `-ignore`. If little else shows, the app did not have enough load during the recording.

## 4. Check the fix

Profile again with the same work and compare. For a run with a fixed amount of work (console, test), diff the profiles: negative numbers are what the fix removed.

```console
$ go tool pprof -top -nodecount=10 -diff_base=before.cpu.pb.gz after.cpu.pb.gz
```

For a web app under load the total CPU depends on the load, so compare the share of the function (`flat%`, `cum%`) and the latency you measure, not the absolute time. For a leak, `inuse_space` of the fixed version should not keep the objects you found (compare `-top` of the two heap profiles).

Repeat until nothing you can change stands out in `top`.

## Snippet for AGENTS.md or CLAUDE.md

```markdown
## Performance work

This app has dotnet-pprof (`Pprof.Start` / `app.MapPprof()`). To find a slow or leaking path:

1. Run the workload and record: `go tool pprof -proto '<app>/debug/pprof/profile?seconds=10' > before.pb.gz`
   (heap: `/debug/pprof/heap?seconds=30`). The app must be under load while it records.
2. `go tool pprof -top -nodecount=15 before.pb.gz`, then `-peek '<Type\.Method>'` and `-list '<Type\.Method>'`
   to find the line. In web apps add `-focus='^<MyNamespace>\.'`.
3. Fix that line only. Record again and compare (`-diff_base=before.pb.gz after.pb.gz` for a fixed workload).
4. A method that is missing was inlined by the JIT: its time is in its caller. Details: docs/agents.md of dotnet-pprof.
```
