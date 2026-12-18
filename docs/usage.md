# Usage: from your code to a flame graph

This page walks through the whole loop with real output: add one line to your app, run it, open the profile with `go tool pprof`, and find the hot spot. If you have used pprof in Go, there is nothing new to learn. If you have not, this is all there is.

For real problems found and fixed with these steps (slow code and memory leaks, console and ASP.NET Core), see [examples.md](examples.md).

All output on this page was recorded with the samples in this repository (.NET 10, Go 1.24, Linux x64). macOS and Windows give the same output.

- [What you need](#what-you-need)
- [1. Console app: one line, files on exit](#1-console-app-one-line-files-on-exit)
- [2. Web app: `go tool pprof <URL>`](#2-web-app-go-tool-pprof-url)
- [3. Analyze in the terminal: top, peek, list](#3-analyze-in-the-terminal-top-peek-list)
- [4. Analyze in the browser: graph and flame graph](#4-analyze-in-the-browser-graph-and-flame-graph)
- [5. Allocations and lock contention](#5-allocations-and-lock-contention)
- [Cheat sheet](#cheat-sheet)
- [Recording these images again](#recording-these-images-again)

## What you need

- The .NET 10 SDK.
- Go, only for `go tool pprof` (`brew install go` on macOS, `winget install GoLang.Go` on Windows, or <https://go.dev/dl/>).
- Graphviz, only for the graph view of the web UI (`brew install graphviz`, `apt install graphviz`, `winget install Graphviz.Graphviz`). The flame graph, `top` and `peek` work without it.

No agent, no `dotnet-trace`, no conversion step. The app writes pprof files (or serves them over HTTP) and `go tool pprof` opens them directly.

## 1. Console app: one line, files on exit

Your code ([samples/ConsoleSample/Program.cs](../samples/ConsoleSample/Program.cs)):

```csharp
using DotNetPprof;

// Go:
//   f, _ := os.Create("cpu.prof")
//   pprof.StartCPUProfile(f)
//   defer pprof.StopCPUProfile()
using var profile = Pprof.Start(new()
{
    Cpu = "out/cpu.pb.gz",
    Allocs = "out/allocs.pb.gz",
    Mutex = "out/mutex.pb.gz",
});

Console.WriteLine($"hash rounds: {Work.Hash(1500)}");          // CPU: SHA256 in a loop
Console.WriteLine($"string chars: {Work.Strings(2_000_000)}"); // allocations: strings
Console.WriteLine($"lock count: {Work.Contend(8, 1000)}");     // contention: 8 threads, one lock
```

Only one profile? `using var _ = Pprof.StartCpuProfile("cpu.pb.gz");` is the same as Go's `pprof.StartCPUProfile`.

Run it, and the files are there when `Main` returns:

![dotnet run, then go tool pprof -top on the written file](images/console-sample.gif)

```console
$ dotnet run -c Release
hash rounds: 365840
string chars: 96888890
lock count: 9610
$ ls out/
allocs.pb.gz  cpu.pb.gz  mutex.pb.gz
$ go tool pprof -top -nodecount=8 out/cpu.pb.gz
File: [dotnet]
dotnet-pprof: on-CPU approximation, threads running managed code only
dotnet-pprof thread samples: External=19911 Managed=2988
dotnet-pprof timings: start=71ms record=3896ms (stop=45ms) etlx=379ms convert=205ms nettrace=1701KB events=40246
Type: cpu
Time: 2026-12-18 15:13:39 UTC
Duration: 3.90s, Total samples = 2.99s (76.70%)
Showing nodes accounting for 2.94s, 98.46% of 2.99s total
Dropped 135 nodes (cum <= 0.01s)
Showing top 8 nodes out of 34
      flat  flat%   sum%        cum   cum%
     1.21s 40.46% 40.46%      1.24s 41.43%  Work.Hash(int32)
     1.02s 34.30% 74.77%      1.02s 34.30%  System.Guid.NewGuid()
     0.39s 13.02% 87.78%      0.39s 13.02%  System.Threading.Thread.LongSpinWait(int32)
     0.15s  5.09% 92.87%      0.15s  5.09%  System.Threading.WaitHandle.WaitOneNoCheck(...)
     ...
```

The three workloads show up as expected: `Work.Hash` (SHA256), `Guid.NewGuid` (called by `Work.Strings`) and the spin wait of the contended lock. The `dotnet-pprof ...` lines in the header are comments written by this library: what the CPU numbers mean, and how long recording and conversion took.

## 2. Web app: `go tool pprof <URL>`

Your code ([samples/SampleApp/Program.cs](../samples/SampleApp/Program.cs)):

```csharp
using DotNetPprof;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapPprof(); // /debug/pprof/*, like Go's net/http/pprof. Protect it in production.

app.MapGet("/cpu", () => Workloads.HashLoop(200));
app.MapGet("/alloc", () => Workloads.AllocateStrings(200_000));
app.MapGet("/lock", () => Workloads.ContendOnLock(8, 200));

app.Run();
```

Start the app and put some load on it:

```console
$ ASPNETCORE_URLS=http://127.0.0.1:5199 dotnet run --project samples/SampleApp
$ while true; do curl -s 127.0.0.1:5199/cpu >/dev/null; curl -s 127.0.0.1:5199/alloc >/dev/null; curl -s 127.0.0.1:5199/lock >/dev/null; done
```

Then, from any machine that can reach the app, point `go tool pprof` at it. Exactly the command you would use for a Go service:

```console
$ go tool pprof 'http://127.0.0.1:5199/debug/pprof/profile?seconds=5'
```

![go tool pprof fetches a 5 second CPU profile from the running app, then top and peek](images/web-pprof-interactive.gif)

```console
Fetching profile over HTTP from http://127.0.0.1:5199/debug/pprof/profile?seconds=5
Saved profile in /home/user/pprof/pprof.[dotnet].samples.cpu.001.pb.gz
File: [dotnet]
...
Duration: 5.13s, Total samples = 4.35s (84.88%)
Entering interactive mode (type "help" for commands, "o" for options)
(pprof) top 6
Showing nodes accounting for 4.28s, 98.39% of 4.35s total
Dropped 37 nodes (cum <= 0.02s)
Showing top 6 nodes out of 44
      flat  flat%   sum%        cum   cum%
     1.56s 35.81% 35.81%      1.56s 35.81%  System.Security.Cryptography.SHA256.HashData
     1.18s 27.01% 62.81%      1.18s 27.01%  System.Threading.Thread.LongSpinWait(int32)
     0.80s 18.36% 81.18%      0.80s 18.36%  System.Guid.NewGuid()
     0.57s 13.19% 94.37%      0.57s 13.22%  System.Threading.Lock.TryEnterSlow(int32,value class ThreadId)
     ...
```

`go tool pprof` saves every fetched profile under `~/pprof/`, so you can open it again later or compare it with `-diff_base`.

| Endpoint | What | Default `seconds` |
|---|---|---|
| `/debug/pprof/profile` | CPU (threads running managed code) | 30 |
| `/debug/pprof/wall` | Wall clock (all managed threads, also waiting ones) | 30 |
| `/debug/pprof/allocs` | Allocations, with the type as the leaf frame `[alloc] TypeName` | 10 |
| `/debug/pprof/mutex` | Lock contention (count and wait time) | 10 |
| `/debug/pprof/heap` | Live heap: allocations of the recording still alive at its end, after a full GC | 30 |

> The web sample above runs with `dotnet run` (Debug). In Release builds, small methods such as `Workloads.HashLoop` are inlined and their time goes to the caller (here a `dynamicClass.lambda_method`). Go's pprof restores inlined frames; EventPipe stacks do not carry that information. See [Known limitations](../README.md#known-limitations).

## 3. Analyze in the terminal: top, peek, list

The interactive commands are the ones you know from Go:

| Command | Use |
|---|---|
| `top 10` | Functions with the most time of their own (`flat`) |
| `top -cum` | Functions with the most time including callees (`cum`): good for finding the entry point |
| `peek <regex>` | Callers and callees of a function, with their share |
| `tree` / `traces` | Full call trees / every sampled stack |
| `web`, `png`, `svg` | Call graph (needs Graphviz) |
| `-tagfocus=thread_state=Managed` | Filter by label (`thread`, `thread_state`) |

`peek` answers "who calls this, and where does its time go?":

```console
(pprof) peek HashLoop
Showing nodes accounting for 4351ms, 100% of 4351ms total
----------------------------------------------------------+-------------
      flat  flat%   sum%        cum   cum%   calls calls% + context
----------------------------------------------------------+-------------
                                            1558ms   100% |   Program+<>c.<<Main>$>b__0_0()
         0     0%     0%     1558ms 35.81%                | Workloads.HashLoop(int32)
                                            1558ms   100% |   System.Security.Cryptography.SHA256.HashData
----------------------------------------------------------+-------------
```

`HashLoop` is called by the `/cpu` endpoint lambda (`<Main>$>b__0_0`), and all of its time is in `SHA256.HashData`.

`list` works but shows no source lines yet: profiles are at function level for now, so `list Work.Hash` prints only the function total.

## 4. Analyze in the browser: graph and flame graph

Open the same profile (a saved file or the URL) in pprof's web UI:

```console
$ go tool pprof -http=: ~/pprof/pprof.[dotnet].samples.cpu.001.pb.gz
$ go tool pprof -http=: 'http://127.0.0.1:5199/debug/pprof/profile?seconds=5'
```

### Flame graph (VIEW > Flame graph)

Click a frame to zoom in, click `root` to zoom out. Here: `Workloads.HashLoop` is 35% of the CPU time, all in `SHA256.HashData`; `Workloads.AllocateStrings` is 20%, almost all in `Guid.NewGuid`.

![Clicking frames in the flame graph](images/web-ui-flamegraph.gif)

![CPU flame graph of the web sample](images/web-ui-flamegraph-cpu.png)

### Graph (VIEW > Graph)

The ASP.NET Core and thread pool frames above your code take a lot of room. Hide them with REFINE > Hide, or with the `h` parameter in the URL, to see just your code. This screenshot hides `^(Microsoft|System\.Threading|System\.Runtime|dynamicClass)`:

![Call graph, framework frames hidden](images/web-ui-graph.png)

The same view in the terminal: `go tool pprof -hide='^(Microsoft|System\.Threading|System\.Runtime|dynamicClass)' -png cpu.pb.gz > graph.png`.

### Top (VIEW > Top)

A sortable table of `flat` and `cum` per function.

![Top table](images/web-ui-top.png)

## 5. Allocations and lock contention

Same workflow, other endpoints (or the other files of `Pprof.Start`):

```console
$ go tool pprof -http=: 'http://127.0.0.1:5199/debug/pprof/allocs?seconds=5'
$ go tool pprof -http=: 'http://127.0.0.1:5199/debug/pprof/mutex?seconds=5'
```

### Allocations

The allocated type is added as the leaf frame `[alloc] TypeName`, so the flame graph shows both who allocates and what. Sample types: `alloc_space` (bytes, the default) and `alloc_objects` (SAMPLE menu, or `-sample_index=alloc_objects`).

```console
$ go tool pprof -top -nodecount=4 out/allocs.pb.gz
File: [dotnet]
dotnet-pprof: GC AllocationTick, one sample per ~100 KB allocated; alloc_objects counts ticks
Type: alloc_space
Duration: 4.11s, Total samples = 257.25MB
Showing nodes accounting for 256.82MB, 99.84% of 257.25MB total
      flat  flat%   sum%        cum   cum%
  228.65MB 88.88% 88.88%   228.65MB 88.88%  [alloc] System.String
   18.36MB  7.14% 96.02%    18.36MB  7.14%  [alloc] System.Byte[]
...
```

![Allocation flame graph: strings from Workloads.MakeString](images/web-ui-flamegraph-allocs.png)

### Lock contention

Sample types: `delay` (wait time, the default) and `contentions` (count). The frames above `Lock.EnterScope` show which lock is contended and from where: here `ContendOnLock`, called both from the `/lock` endpoint and from its `Parallel.For` workers.

```console
$ go tool pprof -top -nodecount=3 out/mutex.pb.gz
File: [dotnet]
dotnet-pprof: Contention Start/Stop, every contention, stack at Start
Type: delay
Duration: 4.11s, Total samples = 5365.49ms (130.40%)
      flat  flat%   sum%        cum   cum%
 5349.06ms 99.69% 99.69%  5349.06ms 99.69%  System.Threading.Lock.TryEnterSlow(int32,value class ThreadId)
...
```

The total can be more than 100% of the duration: several threads wait at the same time.

![Mutex (delay) flame graph](images/web-ui-flamegraph-mutex.png)

## Cheat sheet

| Go | .NET with dotnet-pprof |
|---|---|
| `pprof.StartCPUProfile(f); defer pprof.StopCPUProfile()` | `using var _ = Pprof.StartCpuProfile("cpu.pb.gz");` |
| `github.com/pkg/profile` | `using var _ = Pprof.Start(new() { Cpu = ..., Allocs = ..., Mutex = ... });` |
| `import _ "net/http/pprof"` | `app.MapPprof();` |
| `go test -bench . -cpuprofile cpu.out` | `[PprofDiagnoser]` on a BenchmarkDotNet class |
| `go tool pprof http://host/debug/pprof/profile?seconds=30` | the same |
| `go tool pprof -http=: cpu.out` | the same |
| `go tool pprof -diff_base old.pb.gz new.pb.gz` | the same |

## Recording these images again

The GIFs are recorded with [VHS](https://github.com/charmbracelet/vhs) from the tapes in [docs/tapes](tapes). Run them from the repository root after `dotnet build -c Release` (console) and with the web sample running on `127.0.0.1:5199` (web):

```console
$ vhs docs/tapes/console-sample.tape
$ vhs docs/tapes/web-pprof-interactive.tape
```

The web UI screenshots are of `go tool pprof -http` opened with a headless browser (Playwright, 1400 x 820, scale 2).
