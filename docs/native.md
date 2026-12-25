# The OS CPU samplers and NativeAOT

The API is the same under JIT and NativeAOT: `Pprof.Start`, `MapPprof` and `/debug/pprof/profile` do not change. What changes is where the samples come from:

| | cpu | wall | block | allocs, mutex, heap |
|---|---|---|---|---|
| JIT (Linux) | the OS (Linux perf_event), names from the runtime's jitdump, source lines from the JIT's events | the OS (on-CPU samples + context switches); EventPipe where switches are refused | the OS (perf_event context switches) | EventPipe |
| JIT (Windows x64) | the OS's CPU time per thread, stacks taken by stopping the thread for microseconds ([how](#how-it-works-on-windows)); names and source lines from the runtime's method events | EventPipe | not available | EventPipe |
| JIT (macOS) | the OS's CPU time per thread, stacks taken by stopping the thread for microseconds ([how](#how-it-works-on-macos)); names from the runtime's jitdump, source lines from its method events | EventPipe | not available | EventPipe |
| JIT where no OS sampler can run (Windows arm64, perf_event refused, another process) | the stacks from the runtime (EventPipe SampleProfiler), the amounts from the CPU time that the OS counted for each thread | EventPipe | not available | EventPipe |
| NativeAOT (Linux) | the OS (Linux perf_event), names from ELF symbols, source lines from DWARF | the OS; where switches are refused, the SampleProfiler, read without TraceEvent, names from ELF symbols | the OS | **not available**: refused at the start with `ProfilerUnavailableException` (503 on the endpoints) |

Why allocs, mutex and heap are not available under NativeAOT: in .NET 10 the AOT runtime records allocation and contention events without call stacks (its `EventPipeEnableStackwalk` setting is off, and turning it on crashed the process at the start of a session in our test), and the type name of an allocation is `NULL`. A profile without stacks would only be a total.

The wall profile comes from the OS where it can: on-CPU samples of the task clock (as the cpu profile) plus every interval a thread was off the CPU, blocked or preempted, from the kernel's context switches (as the block profile, preempted time included). Its samples carry `thread_state` `running` or `off-cpu`. This needs what the block profile needs (`kernel.perf_event_paranoid` 1 or lower, or `CAP_PERFMON`); otherwise the wall profile comes from the runtime's SampleProfiler as before. The reason is cost: the SampleProfiler suspends every thread each millisecond, which slowed a busy app by 22% (JIT) and 42% (NativeAOT) in `benchmarks/Overhead`; the OS wall profile costs 2.7% (JIT) and 5.5% (NativeAOT). Two differences: every thread of the process is in it (the runtime's native threads too, not only managed ones), and a thread that stays blocked for the whole recording, never switching in or out, is not seen (the kernel gives a thread's stack only when it switches).

The SampleProfiler fallback of an AOT app needs EventPipe in the binary: the DotNetPprof package sets `<EventSourceSupport>true</EventSourceSupport>` for projects with `PublishAot` unless the project sets it. That adds about 2.5 MB to the binary.

The CPU profile comes from the OS on Linux wherever it can (`CpuSampler.Auto`, the default) because that is the real CPU time of all code. On Windows the OS sampler runs only with `CpuSampler.Os` ([below](#how-it-works-on-windows)). The runtime's SampleProfiler alone cannot say how much CPU a thread used: it counts a thread as on CPU while it runs managed code, also while it waits for a core or for a signal, and not while it is in native code. So where the OS sampler cannot run, dotnet-pprof reads the CPU time that the OS counted for each thread about every 20 ms (Linux `/proc/<pid>/task/<tid>/schedstat`, Windows `QueryThreadCycleTime`, macOS `proc_pidinfo`) and gives it to the stacks that the runtime sampled of that thread in between: first to the samples in managed code, what is left to the samples outside it (native code under a P/Invoke; the runtime's own waits, such as a thread-pool thread waiting for work, get none), and CPU time of threads that the runtime never samples (its JIT and GC threads) to the frame `[cpu time without a sample]` under `[thread <name>, never sampled]`. The total is the CPU time of the process, without the profiler's own threads and the runtime's sampling threads. What this cannot repair is where the runtime takes its samples: it stops a thread only at certain points of its code (safe points), so a function that runs for less than about a millisecond at a time can lose its time to its caller or to the code next to it, and a short call into native code (P/Invoke) can show many times its real share. Such a profile is `Ok`, which here means: the total and the time of each thread are the OS's, and a function that runs for a long time at a stretch has its time; the share of a function made of short pieces is approximate ([measured](#accuracy)). It says that in its comments (`RuntimeSampler`: `The share of a function is APPROXIMATE: ...`), and the HTTP header and BenchmarkDotNet's list name that note next to the `ok`. It is `Degraded`, with `APPROXIMATE cpu: ...`, when the recording itself shows that it could not be corrected: the CPU time could not be read for more than 5 % of it (an OS without a way that we know, or many threads that live for a few milliseconds); more than 10 % of the CPU time of sampled threads has no sample near it; or the CPU time could be read less than every 40 ms on average (reading it is slow with many threads and on macOS: there work in 1.5 ms pieces between waits was at 0.44 to 0.94 of its CPU time, and a native call that blocks at 13 to 27 % of the profile). Threads that waited for cores are not a degradation of their own: the profile says so in the same comment when more than 10 % of the CPU time was used by threads that got less than half of the time their samples stand for (the runtime then finds a thread where it can stop it more often than where it computes), but how much that is did not tell right profiles from wrong ones when measured. A profile is also `Degraded` for a BenchmarkDotNet benchmark (short functions are what a benchmark is made of), and after a fallback from the OS sampler, with the reason and its fix. `CpuSampler.Runtime` picks the runtime's sampler on purpose; `CpuSampler.Os` fails instead of falling back.

The OS sampler also covers what the runtime's sampler cannot:

- **NativeAOT apps.** No EventPipe session and no TraceEvent on this path: the TraceEvent code is trimmed away, so an AOT app publishes without trim or AOT warnings, and the profile shows the AOT-compiled code, not a JIT run of it.
- **Code generated at run time** (a dynamic recompiler, code in `memfd` or anonymous memory), and **native libraries** (OpenSSL, libc, your own `.so`). The SampleProfiler only sees threads while they run managed code.
- **Instruction level.** Every frame keeps its address, so `-addresses` and `-disasm` show where in a method the time goes.

```csharp
using DotNetPprof;

using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz" });   // the same line under JIT and NativeAOT

// Fail instead of falling back to the runtime's sampler:
using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz", CpuSampler = CpuSampler.Os });
```

A project with `PublishAot=true` also behaves like NativeAOT under `dotnet run` (the SDK turns dynamic code off there too), so what you see in development is what the AOT build does.

```console
$ dotnet publish -c Release -r linux-x64      # PublishAot=true
$ ./bin/Release/net10.0/linux-x64/publish/MyApp
$ go tool pprof -top cpu.pb.gz
```

Output of [samples/NativeAotSample](../samples/NativeAotSample/Program.cs) (NativeAOT, Linux x64):

```text
      flat  flat%   sum%        cum   cum%
     402ms 30.99% 30.99%      402ms 30.99%  jit_block_hot
     383ms 29.53% 60.52%      383ms 29.53%  NativeAotSample.Work.IsPrime
     257ms 19.81% 80.34%      265ms 20.43%  [libcrypto.so.3]
     200ms 15.42% 95.76%      200ms 15.42%  [memfd:sample-jit]
       1ms 0.077% 98.30%      295ms 22.74%  System.Security.Cryptography.Interop.Crypto.EvpDigestOneShot
         0     0% 98.30%      296ms 22.82%  System.Security.Cryptography.SHA256.HashData
```

`jit_block_hot` and `[memfd:sample-jit]` are two blocks of machine code the sample writes into a memfd at run time; the first one is named with `NativeCode.Register`.

## Block (off-CPU) profile

```csharp
using var _ = Pprof.Start(new() { Block = "block.pb.gz" });   // or GET /debug/pprof/block?seconds=10
```

Like Go's block profile, it shows where threads wait and for how long: values are `contentions` (count) and `delay` (nanoseconds). The OS records it, so it is the same under JIT and NativeAOT and covers every kind of wait: a lock (`System.Threading.Lock.Enter...`, `Monitor.Enter`), I/O, `Thread.Sleep`, an idle thread pool. Under NativeAOT it stands in for the mutex profile.

- perf_event samples every context switch of each thread with its user call chain, and switch records tell when the thread runs again. A switch where the thread was preempted (it still wanted to run) is not counted.
- The switch happens in the kernel, so the kernel cannot be excluded from the event: this needs `kernel.perf_event_paranoid` **1** or lower (the CPU profile needs 2), or `CAP_PERFMON`. The kernel frames are left out of the stacks.
- Idle threads (the finalizer, the socket event loop, waiting thread pool workers) are counted too; `-focus` or `-tagfocus=thread_name=...` narrows it down.

## Names for generated code

The sampler sees generated code, but no file describes it. Register each block when you emit it:

```csharp
NativeCode.Register(entry, length, $"bb_{guestPc:x}");
```

- Register a block before it runs. Registrations are kept until `NativeCode.Clear()`, also when no profile runs, so blocks emitted before the profile starts are named too.
- Code memory can be reused. A registration that overlaps an earlier one replaces it from that moment on: samples taken before keep the earlier name, samples taken after get the new one (each OS sample carries its time). `NativeCode.Clear()` after a flush of the code cache does the same for every block at once. Replaced registrations are kept only while a profile records. A registration costs about 0.5 µs (a lock, an append and a page lookup).
- The perf map has no times: for reused memory its last name wins.
- `/tmp/perf-<pid>.map` (the perf map format, `START SIZE name` in hex) is read as well. .NET writes one for JIT code with `DOTNET_PerfMapEnabled=1`.
- Code without a name keeps its address and gets the name of its mapping: `[memfd:<name>]`, `[anon]`. `go tool pprof -addresses` still tells the blocks apart.

## Events: cycles, cache and TLB misses, page faults

`PprofOptions.Event` records where a CPU or kernel event happens instead of where time goes, like `perf record -e`:

```csharp
using var profile = Pprof.Start(new()
{
    Event = new() { Name = "minor-faults", Path = "out/faults.pb.gz" }, // Period = 0: the default for the event
});
```

```console
$ go tool pprof -top out/faults.pb.gz      (samples/ProfileCheck --event minor-faults: 256 MB touched once)
Type: minor-faults
      flat  flat%   sum%        cum   cum%
     65536 99.10% 99.10%      65557 99.14%  Workload.TouchPages
```

- The names are `perf list`'s: `cycles`, `instructions`, `cache-references`, `cache-misses`, `branch-misses`, `ref-cycles`, cache events (`L1-dcache-load-misses`, `LLC-load-misses`, `dTLB-load-misses`, `iTLB-load-misses`, ...), raw codes (`r01c4`), and the software events `page-faults`, `minor-faults`, `major-faults`, `cpu-migrations`.
- A sample is taken every `Period` events of a thread and stands for that many, so a function's value is how many of the events happened in it. The defaults give about a sample per millisecond of a busy thread (1,000,003 cycles or instructions, 100,003 cache accesses, 10,007 misses, every fault).
- Hardware events need a PMU that the kernel exposes (`ls /sys/bus/event_source/devices` shows `cpu`, or `cpu_core` and `cpu_atom` on a hybrid Intel CPU, `armv8_*` on arm64). Many cloud VMs and containers have none: the start is refused with a message that says so. WSL2 has one. On a hybrid CPU each core type's PMU counts on its own cores.
- If the kernel throttles the sampling (more samples per second than `kernel.perf_event_max_sample_rate`), some samples are missing and the counts would be too low: the profile is refused, with the advice to raise the period. The cpu, wall and block profiles are still written when their sampling is throttled, as `Degraded` with a `Throttled` issue: their values are low for those stretches.
- Like the cpu profile: user space, and the kernel too where `kernel.perf_event_paranoid` is 1 or lower; every thread; JIT and NativeAOT; names, lines and addresses the same.
- Checked against the kernel's own count (a counting perf event in each thread): `scripts/check-events.sh`. On WSL2 (AMD Ryzen 9 7950X3D, kernel 6.6, perf_event_max_sample_rate 1750, so the default periods were 13,729,979 cycles, 54,919,909 instructions and 457,667 misses), two runs each under JIT and NativeAOT:

  | event | JIT | NativeAOT |
  |---|---|---|
  | cycles | −0.04 … −0.76% | −0.03 … −0.50% |
  | instructions | −0.36 … −1.58% | −0.81 … −1.20% |
  | cache-misses | −0.30 … −0.39% | −0.07 … −0.26% |
  | dTLB-load-misses | −0.63 … −0.92% | −0.23 … −0.59% |
  | branch-misses | −0.24 … −0.25% | −0.23 … −0.24% |
  | minor-faults | +0.01% | +0.00% |

  The profile is at most about one period short per thread (the last, partial period has no sample). `LLC-load-misses` does not exist on that CPU: the start is refused.

## Instruction level

```console
$ go tool pprof -top -addresses cpu.pb.gz
     0.33s 25.48%  00005642a7661635 NativeAotSample.Work.IsPrime .../publish/NativeAotSample
```

`-disasm` needs the binary with its symbols: publish with `-p:StripSymbols=false` (the default puts them into a separate `.dbg` file, which has no code). The `pprof` binary of github.com/google/pprof (`go install github.com/google/pprof@latest`) showed the annotated instructions with source lines; `go tool pprof` of Go 1.24 printed the routine but no instructions.

### Code without a file: JIT code, memfd

JIT code, ReadyToRun code and code generated into memfd or anonymous memory have no ELF file for `-disasm` to read. With `CodeDirectory` set, the OS-sampled profiles (cpu, wall, block, event) save the code of their sampled functions, as it is in memory when the profile is written, into small ELF files there (the code at its runtime address and a symbol per function), and the profile's mappings point at them:

```csharp
using var profile = Pprof.Start(new() { Cpu = "out/cpu.pb.gz", CodeDirectory = "out/code" });
```

```console
$ go tool pprof -disasm 'jit_block_hot' out/cpu.pb.gz
ROUTINE ======================== jit_block_hot
     400ms      400ms (flat, cum) 20.84% of Total
         .          . 7fe85ba7a000: PUSHQ BP
         .          . 7fe85ba7a001: MOVQ SP, BP
     400ms      400ms 7fe85ba7a004: DECQ DI                                 ;jit_block_hot memfd:sample-jit (deleted)
         .          . 7fe85ba7a007: JNE 0x7fe85ba7a004
```

- Only code that is still mapped as it was sampled is saved: a block registered with `NativeCode.Register` and replaced by a later registration, or memory unmapped before the end, is left out (its bytes could be something else by then). Keep generated code mapped until the profile is written, as the NativeAOT sample does.
- Samples of code that was replaced keep the earlier name, but have no address in a profile with saved code (the profile's comments say how many): pprof assigns samples to instructions by address alone, and would show their time on the code that is there now.
- Where the code cannot be saved (a full disk, no access to `CodeDirectory`), the profile is written without it and has the issue `CodeNotSaved`.
- Code the app rewrites in place after it ran is saved as it is at the end.
- The files are named by mapping, address and a hash of their content, and are never changed: each profile keeps the code it was written with, also when several profiles or recordings share the directory. Files are not deleted; empty the directory when its profiles are not needed any more. Functions far apart go to separate files. The console sample (JIT) saves about 2 MB for 330 functions.
- `go tool pprof` reads these files (its regexp may not take `$`: use `'Work\.Hash'`, not `'Work\.Hash$'`), and so does github.com/google/pprof (with objdump).

```console
$ pprof -disasm 'IsPrime' cpu.pb.gz
         .          .      9f633: idivl	%ecx
     299ms      299ms      9f635: testl	%edx, %edx
      71ms       71ms      9f639: incl	%ecx                               ;NativeAotSample_Work__IsPrime Program.cs:44
```

## How it works

- `perf_event_open` on every thread that exists at the start (`/proc/self/task`; threads created later inherit the event), as a software task-clock event: the kernel interrupts a thread after each 1 ms of its own CPU time (the SampleProfiler's period) and writes the instruction pointer and the user-space call chain into a ring buffer mapped into the process. A reader thread drains the buffers every 10 ms, and every 100 ms reads the names of new threads and the process's memory mappings.
- The task clock is a software event, so it works in VMs and containers without a hardware PMU, and its period is in nanoseconds.
- Names: `/proc/self/maps` (read during the recording, so code unmapped before the end is still known), then `NativeCode.Register`, the perf map, the runtime's jitdump (under JIT), and the ELF symbols of each mapped file. For a NativeAOT app the symbols come from `<app>.dbg` next to the binary (found through `.gnu_debuglink`). ILC symbols (`S_P_CoreLib_System_Collections_Generic_List_1<Int32>__Add`) become C#-like names (`System.Collections.Generic.List<Int32>.Add`); the raw symbol is kept as the function's system name.
- The OS-specific part is only the sampler (raw addresses per thread). Symbols and the pprof writer are shared, so the samplers of other OSes stand beside it (`ISampleSource`, `ISymbolizer`).

## How it works on Windows

Windows has no sampler that a process may use without administrator rights (ETW's needs them). So dotnet-pprof takes the samples itself (x64, .NET 10 under JIT), where it is asked to: `CpuSampler = CpuSampler.Os` in `Pprof.Start`'s options or in `MapPprof`'s (`PprofEndpointOptions.CpuSampler`). It stops threads of the app, which the runtime's sampler does at the runtime's own safe places only; so without that choice (`CpuSampler.Auto`) the cpu profile on Windows is the runtime's, and that is no fallback.

- At random moments, so that it does not run in step with work that repeats, a loop looks at the cycle counter of every thread of the process (`QueryThreadCycleTime`). A thread whose counter goes on between two reads is on a CPU at this moment, and only such a thread is stopped: `SuspendThread`, `GetThreadContext`, a copy of up to 64 KB of its stack, `ResumeThread`. That holds it for about 10 microseconds. A waiting thread is never touched. The loop keeps itself to 1/120 of the machine (a thirtieth of a core with 4 cores, at most a tenth of one): with more to do its looks are further apart. With 4 cores that comes to 270 samples a second with one busy thread and 450 with 12, fewer than on Linux. The profile's comments say how often it looked. A recording of a second gives a rough picture only: for a small share, record for longer.
- **When it looks, and what that costs.** The loop only waits for a timer; it never spins. A timer of Windows ends at an interrupt of the clock (about every 0.5 ms for the timer that the loop uses), and at such an interrupt Windows also wakes the threads of the app whose `Sleep`, `Task.Delay` or timed wait is over. So every look is right after an interrupt, in step with such threads: `SamplerStress phase` counts the looks by the time since a thread woke, and the first half millisecond after a timer was seen 0.1 to 2 times as often as the rest (a thread that another thread wakes was seen evenly). The loop leaves out a thread that the same interrupt has just woken, but no rule of that kind removes the error: this is the limit in the last row of the [table](#accuracy). A profile whose CPU time is for more than 5 % in threads that were often found just woken says so (`StartsAtClockTicks`, which does not make it `Degraded`: functions of a millisecond or more are right). Looks at moments between two interrupts did remove it when they were tried (0.83 to 1.28 instead of 0.49 to 0.95 for a function of 0.25 ms), but the loop has to spin up to such a moment, at 4 to 18 % of a core, and a library should not burn CPU time to wait.
- The values are the CPU time that the thread used, from the same counter, in user and kernel mode: up to 16 samples in a row share what the thread used over them. So the total and each thread's time are the OS's. What has no sample (a thread that ended within a few milliseconds) is at `[cpu time without a sample]`.
- **What keeps the app from standing still.** The loop is a native library of 6 KB without a C runtime ([source](../src/DotNetPprof/Native/Sampling/Windows/native/dotnet_pprof_sampler.c)), `dotnet_pprof_sampler.dll`, in the package under `runtimes/win-x64/native`. While a thread is stopped, the loop makes system calls on that thread and nothing else: it takes no lock, allocates nothing and runs no .NET code, so it cannot wait for something that the stopped thread holds. (A loop in C# froze the process at once: the GC stops it while it holds a stopped thread, and then waits for that thread.) Should one of these system calls still not return (another program's hook in it), a second thread resumes the stopped one after 20 to 40 ms; in two hours of the stress test on a 32-thread PC it did so twice. `samples/SamplerStress` runs GCs, exceptions, the JIT, assembly loading, thread starts, locks, the native heap and the loader against it, and CI does too.
- **What keeps the process from hanging when it ends.** `Pprof` stops the sampler before an ordinary exit. A process can also end at once (`ExitProcess` from native code). Windows then ends every other thread first; if the loop ended right after it had suspended the thread that is ending the process, nobody would resume it. That did happen: 6 of 3000 such exits hung on a 32-thread PC. Windows holds the loader lock while it ends the threads, so the loop suspends a thread only while it has that lock itself, and with it none of 6900 hung. The loop only tries to take the lock and never waits for it; while another thread has it (a DLL is being loaded), there is no sample. A thread that loads a DLL, starts or ends can wait for the loop for those microseconds (on a machine with far more busy threads than cores longer: 78 ms at most in two hours of the stress test, when the thread to be stopped had just lost its core). The two functions for the lock (`LdrLockLoaderLock`, `LdrUnlockLoaderLock` in `ntdll.dll`) are exported by Windows but not documented by Microsoft; where they are missing, the sampler is refused.
- The stacks are walked afterwards from the copies. Code in modules (native and ReadyToRun) has the unwind tables that Windows requires, and they are read directly. For code that the JIT made, the frame is told from the machine code (the next epilog), and each return address has to follow a call. The runtime could be asked for its tables (`RtlLookupFunctionEntry`), but that crashed the process in the stress test when a dynamic method was freed at that moment. Against those tables (`SamplerStress walk`, 125 runs of 12 to 20 s on runners and the PC), 0.02 to 0.41 % of the stacks stopped too early (`[truncated]`) and at most 0.07 % had a wrong caller. A thread that has ended is let go of at the next list of the threads (every 20 ms or so), so a long recording of an app that starts and ends threads holds nothing of them.
- **The sampler's own code is compiled once.** Its managed code (reading the samples, walking the stacks) first runs when a recording begins, in the middle of the app's life. The runtime compiles code in tiers: quickly at first, and a second time, optimized, after 30 calls. In an app that makes and drops code all the time (some hundred dynamic methods a second and collectible assemblies, in `SamplerStress stress`) that second compilation of the sampler's code was followed, on .NET 10.0.15, by a state of the runtime that lasted: its code heaps came and went at new addresses, the table by which it finds code by address grew with each of them (blocks of 2048 bytes that it never frees: 1.2 MB a minute, 9 to 42 MB of native heap in 30 minutes), and methods were compiled at half the speed. It was there in 21 of 21 such runs and in none of 12 with `DOTNET_TieredCompilation=0` or with a call count that is never reached. So the sampler's methods are marked `AggressiveOptimization`: compiled once, optimized, outside the tiers (0 of 6 runs after that; the version before, in the same hour, 3 of 3). What is not ours stays: code of the class library that begins to run late does the same to such an app without any sampler (4 of 4 runs had the additional code heaps, 3 of them the slow compiling), and so can the class library's code that the sampler calls. An app that makes no code at run time showed none of it, with either version.
- Names: `NativeCode.Register`, then the runtime's method events, from a small EventPipe session, which also has the source lines. Native modules show by their name (`[coreclr.dll]`), without their functions.
- Where the DLL cannot be loaded (it was left out of the deployment, or a policy blocks it), or the process has one core only, `CpuSampler.Os` fails with the reason: it never falls back silently.

## How it works on macOS

macOS has no sampler that a process may use without administrator rights either (Instruments and `sample` read another process, and need them or an entitlement). So dotnet-pprof takes the samples itself (Apple silicon and Intel, .NET 10 under JIT):

- About every millisecond a loop looks at the kernel's CPU time and run state of every thread of the process (`thread_info`). Only a thread that is running, or ready to run, is stopped: `thread_suspend`, its registers (`thread_get_state`), its exact CPU time, a walk along its frame pointers, `thread_resume`. A waiting thread is never touched, and threads that have waited for long are looked at less often.
- The times between two looks are random (exponential, 1 ms on average). With a regular clock the profile was wrong: macOS lets the timers of the app fire together with the sampler's, so the first function after every wait showed 1.4 to 1.8 times its CPU time. The loop keeps its own CPU time at about 1/20 of a core: with hundreds of threads it looks less often, but at least every 30 ms on average (with about 220 busy threads on the runners it used 7 to 9 % of a core). The profile's comments say how often it looked, and for how long threads were stopped.
- The value of a sample is CPU time from the kernel, in user and kernel mode. The samples that a thread got between two waits share the CPU time it used there equally: they come at random times, so each of them stands for the same time. What has no sample is at `[cpu time without a sample]`; above 10 % the profile is `Degraded` (`ThreadsNotSampled`). It is also `Degraded` (`Throttled`) when the loop looked only every 3 ms or less often: then it can miss a wait, and gives too much to what runs right after one.
- **What keeps the app from standing still.** The loop is a small native library ([source](../src/DotNetPprof/Native/Sampling/MacOS/native/dotnet_pprof_sampler.c)), `libdotnet_pprof_sampler.dylib`, in the package under `runtimes/osx-arm64/native` and `runtimes/osx-x64/native`, on a thread that the .NET runtime does not know. While a thread is stopped, the loop makes Mach calls on it, one of which copies its stack, and nothing else: it takes no lock, allocates nothing and runs no .NET code, so it cannot wait for something that the stopped thread holds. (A loop in C# froze the process at once: the GC stops it while it holds a stopped thread, and then waits for that thread.) The thread has every signal blocked, so no handler of the app runs on it. The loop itself can be made to stand still while it holds a thread: at each GC the .NET runtime asks the kernel for the registers of every thread of the process, one after the other (`FlushProcessWriteBuffers`), which stops each thread until the asking thread has had a core again, and on a crowded machine that took up to 0.7 s. So a second thread of the library watches: a thread that has been held for longer than 1 ms is resumed by it, and the loop drops that sample (the CPU time goes to the thread's next sample). With it the longest hold in 300 recordings of the stress run was 2.0 ms on an Apple M4, where the watching thread stepped in 4 to 7 times per recording. That covers the loop's own resume call too: a thread that is still suspended 1 ms after the loop went to resume it is resumed by the watching thread. What remains: the watching thread can be late itself. On GitHub's virtual machines, with about 220 busy threads on 3 or 4 cores, the longest hold was 12 ms (Apple silicon) and 18 ms (Intel) in CI, and 12.5 ms and 25 ms in 64 further runs of 90 s (about 1,650 recordings); `SamplerStress stress` fails above 100 ms. The profile's comments give the longest hold of the recording, and how often the watching thread stepped in. `samples/SamplerStress` runs GCs, exceptions, the JIT, assembly loading, thread starts, locks, malloc and the loader against it, and CI does too, also with the server GC.
- **What it costs the app** (Apple M4, 10 cores, .NET 10, [samples/ImpactCheck](../samples/ImpactCheck), each number against the same app without a recording). An app that keeps every core busy did 0.94 to 0.99 of its work with server GC (the runtime's sampler: 0.71 to 0.92) and 0.88 to 0.92 with workstation GC (0.85 to 0.91). An ASP.NET Core app with 32 connections answered at the 99th percentile in 1.8 ms at 30 % of its capacity (without: 1.8 ms; the runtime's sampler: 1.9 ms), in 3.0 ms at 70 % (2.7 ms; 12 ms) and in 14 ms at 90 % (12 ms; 297 ms, and it no longer kept up). Most of the 10 % with workstation GC is not the sampler: every cpu recording of an OS sampler, on Linux too, opens a session of the runtime's events for the source lines, and where the app runs many GCs a second the runtime is slower while any such session is open. On GitHub's virtual machines the same measurement varied too much between rounds to say more.
- Names: `NativeCode.Register`, then the runtime's jitdump (`/tmp/jit-<pid>.dump`, on for the recording, as on Linux). Native libraries show by their name (`[libcoreclr.dylib]`), without their functions. On arm64 the link register puts back the caller of a leaf function, as on Linux.
- Where the library cannot be loaded, and under Rosetta (an x64 process on Apple silicon, where stopping a thread has been [reported to hang](https://developer.apple.com/forums/thread/701137)), the profile falls back to the runtime's sampler, `Degraded` (`SamplerFallback`), with the reason; `CpuSampler.Os` fails instead.
- .NET 10 on macOS can hang by itself, without any sampler, when a thread calls itself without a pause while GCs run: the GC never gets that thread to stop. `DEEP=1 SamplerStress none 60` shows it now and then.

## Permissions

User-space sampling of your own process is allowed with `kernel.perf_event_paranoid` 2 or lower, the upstream default. When it is refused, `Pprof.Start` throws `ProfilerUnavailableException` with the reason and the fix (the endpoints answer 503 with it):

- `kernel.perf_event_paranoid` above 2 (Debian and Ubuntu ship kernels where 3 or 4 blocks everyone): `sudo sysctl kernel.perf_event_paranoid=2`, or give the process `CAP_PERFMON`.
- Containers: the default seccomp profile of Docker blocks `perf_event_open`. Run with `--cap-add PERFMON` (Kubernetes: `securityContext.capabilities.add: [PERFMON]`) or a seccomp profile that allows it.
- Windows: no rights are needed. The names need the runtime's diagnostics port (`DOTNET_EnableDiagnostics` not 0).
- macOS: no rights and no entitlement are needed, as the process looks only at itself. The names need the runtime's diagnostics port, or `DOTNET_PerfMapEnabled=1` at the start.
- Off Linux, there is no OS sampler for NativeAOT yet: the cpu and wall profiles are refused with `ProfilerUnavailableException`.
- Under JIT the names of .NET methods come from a jitdump that the runtime is asked for through its diagnostics port. With the port off (`DOTNET_EnableDiagnostics=0`) the OS sampler is refused rather than give a profile without names; start the app with `DOTNET_PerfMapEnabled=1` to have the runtime write the names without the port (the source lines of JIT code are missing then, and the profile says so).

## Limitations

- **Linux** x64 and arm64, and **Windows** x64 and **macOS** arm64 and x64 under JIT for the cpu profile (all run in CI). `wall` on Windows and macOS still comes from the runtime's sampler; block, event and `CodeDirectory` are Linux only. The points below are about Linux, except where they name another OS. On arm64 a leaf function that saves no frame record has its return address only in the link register: the sampler records x30 with each sample and puts the caller back when it is not already the next frame.
- **Call stacks follow frame pointers.** .NET code (JIT and NativeAOT) keeps them. Code without them loses its callers: a leaf of generated code that does not push `rbp` / `x29` shows its caller's caller, and libraries built with `-fomit-frame-pointer` cut the stack. Make generated blocks keep the frame pointer (`push rbp; mov rbp, rsp` ... `pop rbp; ret`), as the sample does.
- **Kernel time.** The cpu profile counts the time a thread spends in the kernel (system calls, page faults). Where the kernel may be sampled (`kernel.perf_event_paranoid` 1 or lower, or `CAP_PERFMON`) it is a `[kernel]` frame on top of the user stack that entered it; the kernel's own functions are not resolved. Where it may not (paranoid 2), the process's kernel time is measured (getrusage, less the profiler's own threads) and shown as one frame, `[kernel, not sampled]`, so the total is still the real CPU time.
- Threads that exist at start are opened one by one; threads started later inherit the events (one buffer per CPU), so a short-lived thread is sampled too.
- **Source lines of NativeAOT code** come from the DWARF line table that ILC writes, in the `.dbg` file next to the binary (the default `StripSymbols`) or in the binary itself (`-p:StripSymbols=false`); keep the `.dbg` file with the binary. A prologue gets the method's first line; compiler-generated code without lines (unboxing and P/Invoke stubs, `__managed__Main`) has none. Native libraries get lines too when their debug files are installed (`/usr/lib/debug`). Methods inlined by ILC show as their caller, on the caller's line.
- The name guess turns every `_` in a type name into `.` (ILC writes both as `_`).
- **Windows**: a stack deeper than 64 KB keeps its inner part, with the root `[truncated]`. The time in the kernel is at the function that called it, not at a frame of its own. With hundreds of busy threads and few cores a thread that is asked to stop first has to get a core again; that wait is the scheduler's, and it made single samples late by up to 1.5 s in the stress test (226 threads on 4 cores).
- Under JIT, managed code is anonymous memory (JIT code) or bytes of a `.dll` mapping (ReadyToRun code) to the OS. For the recording the runtime is asked, through the diagnostics port, for a jitdump (`/tmp/jit-<pid>.dump`, every JIT and ReadyToRun method in use): it is turned off and deleted at the end, unless the app set `DOTNET_PerfMapEnabled` itself. Source lines of JIT code come from a small EventPipe session (the JIT's IL-to-native maps) and the app's portable PDBs. Precompiled (ReadyToRun) code has no IL map in the trace: for an assembly with its PDB next to it (an app published with `PublishReadyToRun`), the map is read from the image's DebugInfo section. The framework has names but no lines (its PDBs are not on disk).
- Under JIT, a frame-pointer walk skips a caller in two cases: a method the JIT compiled without a frame (optimized code may omit it), and an OSR method (a long loop moved to optimized code while it runs), which saves the frame pointer of its tier-0 version's caller. The call instruction before each return address tells which method was called there; when that is not the frame below it, the hidden method is put back (x64: `call rel32`, `call [rip+cell]`; arm64: `bl`, and `blr` after the target was loaded with movz/movk, adrp/add or ldr; the profile's comments count them). Calls through a register (virtual, interface, delegate) cannot be read this way.
- The runtime's own native code (`libcoreclr.so`, `libclrjit.so`) is stripped: it shows as `[libcoreclr.so]`.
- The SampleProfiler wall profile (the fallback) under NativeAOT counts every thread the runtime knows, also the diagnostics socket loop; the profiler's own readers are left out. The AOT SampleProfiler does not say whether a thread was running, so there is no runtime-sampled cpu profile under AOT; the OS sampler gives it.
- One ring buffer per CPU (128 KB for cpu and event, 1 MB for context switches) and one file descriptor per thread and CPU, per sampler (cpu, event, and context switches for block and wall). Where the locked-memory limit (`kernel.perf_event_mlock_kb`, `RLIMIT_MEMLOCK`) refuses 1 MB, the context-switch buffer is halved, down to 256 KB, and the profile says so (`BufferReduced`). The start is refused (`ProfilerUnavailableException`, with the numbers) when those descriptors would leave less than a quarter of `ulimit -n` (at least 256) free for the app; under JIT the cpu profile then comes from the runtime's sampler and says why. Raise the limit (`ulimit -n`, systemd `LimitNOFILE`, `docker --ulimit nofile`) for many threads on many CPUs.
- **Lost records.** The reader drains the buffers every 10 ms, and as soon as one is half full. When the kernel still drops records (a buffer full), the off-CPU intervals in flight are left out rather than stretched over the gap, and the comments give the share lost. A profile that lost more than 1% of its records, or of its off-CPU intervals (for block the blocked ones, for wall every off-CPU one, preempted included: each profile by its own), is not written: its output's `Error` is a `ProfileDataLostException` with the numbers, also as data in `Quality` (the other profiles of the recording are written; the endpoints answer with an error status and the reason). Below 1%, the profile is written and its `Quality` is `Degraded` (`RecordsLost`). That happens with hundreds of thousands of context switches per second, for the block and wall profiles. The overhead is measured with `benchmarks/` (see its README): about 1% (JIT) and 2.6% (NativeAOT) for cpu, wall and block together on a busy 4-core machine, and about 50 KB/s allocated while recording.

## Accuracy

`samples/ProfileCheck` runs threads with a known workload (spin 1000 ms, spin 500 ms, sleep 1000 ms, hold a lock 600 ms, wait for it) and writes what the kernel says each thread used (`/proc/thread-self/stat`) next to the profiles; `scripts/smoke.sh` checks that each profile is within 15% of it, and that without perf_event (a seccomp filter) the JIT cpu profile falls back, says so, and is within the same 15% (a sleeping thread: below 20 ms). On a 4-vCPU Linux VM (.NET 10):

| | cpu (vs kernel user time) | wall (vs elapsed) | block (vs elapsed) |
|---|---|---|---|
| NativeAOT | spin 972 / 960 ms, lock holder 592 / 570 ms | sleep 996.9 / 1000, lock waiter 595.9 / 596 | sleep 1000.1 / 1000, lock waiter 595.9 / 596 |
| JIT | spin 867 / 890 ms, lock holder 528 / 520 ms | sleep 999.3 / 1001, lock waiter 599.2 / 601 | sleep 1000.1 / 1001, lock waiter 598.8 / 601 |
| JIT without perf_event (the runtime's stacks, the OS's CPU time per thread) | spin 872 / 850 ms, lock holder 474 / 470 ms | | |

What the cpu profile of the runtime's sampler (with the OS's CPU time per thread) gives per function, as profile / the function's own CPU time from the thread's CPU clock (`scripts/sampler-check.sh runtime`, .NET 10; Linux on GitHub runners with 4 cores, Windows on a runner and on a 16-core desktop PC, macOS on an Apple M4 with 10 cores):

| workload | Linux | Windows | macOS (arm64) |
|---|---|---|---|
| one thread, 8 functions of 0.2 to 0.4 s each | 1.00 | 0.96 to 1.02 | 0.95 to 1.02 |
| as many busy threads as cores, functions of 0.3 to 0.5 s | 0.94 to 1.01 | 0.94 to 1.14 | 0.99 to 1.01 |
| one busy thread among waiting ones | 1.00, the waiting ones 0 | 0.98 to 1.02, the waiting ones 0 | 1.00, the waiting ones 0 |
| 1.5 ms pieces between waits of 20 ms | 0.93 to 1.01 | 0.64 to 1.10 | 0.87 to 0.98 (on a GitHub runner, which reads the CPU time only every 50 to 60 ms: 0.44 to 0.94, `Degraded`) |
| a web API under light load, 1 to 2 ms per function | | 0.56 to 1.08 | |
| async methods of 0.6 to 1.7 ms on the thread pool | | 0.30 to 1.32 | |
| three times as many busy threads as cores, 1.5 ms pieces | 0.73 to 1.01 | 0.74 to 3.14 | 0.87 to 1.18 |
| two functions of 0.2 and 0.6 ms called in turn | 0.20 and 0.98 | 0.06 and 0.97 | 0.00 and 1.13 to 1.20 |
| a native call that blocks for 3 ms between work (CPU time: under 1 %) | 2 % of the profile | 2 to 5 % | 8 to 13 % (runner: 13 to 27 %) |

The first three rows are what `Ok` stands for, and `scripts/smoke.sh` fails on every OS when a profile that says `Ok` has one of those functions outside 0.75 to 1.3. The rows below them are why the profile says that the share of a function is approximate. The OS sampler on Linux has the same workloads within 3 %.

The OS sampler on macOS, measured the same way (`scripts/sampler-check.sh os`, six recordings) on GitHub's runners, which are virtual machines with 3 (Apple silicon) and 4 (Intel) cores. A look at the threads costs far more on the Intel ones: the sampler looked every 3 to 19 ms there, so that nearly every profile is `Degraded`, and single recordings scatter:

| workload | Apple silicon, each recording | Intel, each recording | Intel, six together |
|---|---|---|---|
| one thread, 8 functions of 0.2 to 0.4 s each | 0.98 to 1.02 | 0.84 to 1.39 | |
| as many busy threads as cores, functions of 0.3 to 0.5 s | 0.99 to 1.00 | 0.87 to 1.19 | |
| three times as many busy threads as cores, 1.5 ms pieces | 0.90 to 1.09 | 0.88 to 1.10 | 0.92 to 1.03 |
| 1.5 ms pieces between waits of 20 ms | 0.89 to 1.10 | 0.85 to 1.12 | 0.99 to 1.01 |
| 1.5 ms pieces between waits of 100 ms | 0.79 to 1.10 | 0.67 to 1.35 | 0.82 to 1.10 |
| 0.25 ms pieces between waits of 5 ms | 0.75 to 1.22 | 0.60 to 1.65 | 0.87 to 1.21 |

In the last row the first function after the wait gets too much on Intel: a timer of the app that ends together with the sampler's cannot be told from chance when the wait before it was not seen.

The Windows sampler (`scripts/sampler-check.sh os`; twelve runs on GitHub runners with 4 cores, ten on a desktop PC with 32 hardware threads; the reference is the thread's cycle counter):

| workload | runners | desktop PC |
|---|---|---|
| as many busy threads as cores, functions of 0.3 to 0.5 s | 0.93 to 1.04 | 0.93 to 1.03 (one run of ten: 0.82 to 1.26) |
| 1.5 ms pieces between waits of 20 ms | 0.75 to 1.13 | 0.68 to 1.13 |
| the same with other threads busy | 0.83 to 1.05 | 0.90 to 1.06 |
| a native call that blocks for 3 ms between work: the work | 0.92 to 1.07 | 0.96 to 1.08 |
| two functions of 0.2 and 0.6 ms called in turn | 0.92 to 1.08 and 0.98 to 1.05 | 0.94 to 1.11 and 0.99 to 1.04 |
| three times as many busy threads as cores | 0.98 to 0.99 | 0.93 (one run) |
| three functions of about 0.25 to 0.5 ms right after a wait for a timer: the first, and the two after it | **0.19 to 0.47**, 0.94 to 1.50 | **0.08 to 0.23**, 0.88 to 2.34; some hours later on the same PC **1.18 to 1.39**, 0.87 to 1.03 |

The last row is its limit, also in a profile that says `Ok`: the timers of the app and of the sampler end at the same interrupts of the clock, so the sampler sees a thread at the same few moments after each such wait, and what the thread does in its first millisecond is given to what stands next to it, one way or the other. Which way depended on the state of the PC's clock (other programs set how often it interrupts), not on the app. Such a profile has the note `StartsAtClockTicks` (in all of 6 such runs on the PC and 7 of 8 on runners). In a web API under load for 30 minutes, functions of 0.3 s were at 0.99 to 1.08 and two of about 0.05 ms at 0.27 and 0.78 (stopping a thread takes about 0.01 ms). The total and the time of each thread are not affected.

What it costs, on the same PC (`benchmarks/Overhead`): with all 32 hardware threads busy the slowest worker took 8 to 12 % longer (the runtime's sampler: 9 to 14 %), with 16 busy ones up to 2 % (5 %). The CPU time that it uses itself is 1 to 3 % of that of the app with 16 or 32 busy threads, and about 5 % with 4. With an app that only waits, the sampler and its reader used under 3 % of one core. On a runner with 4 cores, all busy: within the noise of the runner in two rounds of three (0 to 2 %), 13 % in the third.

The runtime's SampleProfiler fires every ~1.2–1.4 ms, not every 1 ms; each sample is weighted by the time to the thread's next sample, so wall time adds up.
