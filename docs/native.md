# NativeAOT and the OS CPU sampler (Linux)

The API is the same under JIT and NativeAOT: `Pprof.Start`, `MapPprof` and `/debug/pprof/profile` do not change. What changes is where the samples come from:

| | cpu | wall | block | allocs, mutex, heap |
|---|---|---|---|---|
| JIT (default) | the runtime (EventPipe SampleProfiler) | EventPipe | the OS (perf_event context switches) | EventPipe |
| JIT with `CpuSampler = CpuSampler.Os` | the OS (Linux perf_event) | EventPipe | the OS | EventPipe |
| NativeAOT (Linux) | the OS (Linux perf_event) | the SampleProfiler, read without TraceEvent, names from ELF symbols | the OS | **not available**: refused at the start with `ProfilerUnavailableException` (503 on the endpoints) |

Why allocs, mutex and heap are not available under NativeAOT: in .NET 10 the AOT runtime records allocation and contention events without call stacks (its `EventPipeEnableStackwalk` setting is off, and turning it on crashed the process at the start of a session in our test), and the type name of an allocation is `NULL`. A profile without stacks would only be a total.

The wall profile of an AOT app needs EventPipe in the binary: the DotNetPprof package sets `<EventSourceSupport>true</EventSourceSupport>` for projects with `PublishAot` unless the project sets it. That adds about 2.5 MB to the binary.

The OS sampler covers what the runtime's sampler cannot:

- **NativeAOT apps.** No EventPipe session and no TraceEvent on this path: the TraceEvent code is trimmed away, so an AOT app publishes without trim or AOT warnings, and the profile shows the AOT-compiled code, not a JIT run of it.
- **Code generated at run time** (a dynamic recompiler, code in `memfd` or anonymous memory), and **native libraries** (OpenSSL, libc, your own `.so`). The SampleProfiler only sees threads while they run managed code.
- **Instruction level.** Every frame keeps its address, so `-addresses` and `-disasm` show where in a method the time goes.

```csharp
using DotNetPprof;

using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz" });   // the same line under JIT and NativeAOT

// Under JIT, the OS sampler on request (for example to see generated code):
using var _ = Pprof.Start(new() { Cpu = "cpu.pb.gz", Allocs = "allocs.pb.gz", CpuSampler = CpuSampler.Os });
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

- Registrations are kept until `NativeCode.Clear()`, also when no profile runs, so blocks emitted before the profile starts are named too. A later registration at the same start wins (a reused code cache slot).
- `/tmp/perf-<pid>.map` (the perf map format, `START SIZE name` in hex) is read as well. .NET writes one for JIT code with `DOTNET_PerfMapEnabled=1`.
- Code without a name keeps its address and gets the name of its mapping: `[memfd:<name>]`, `[anon]`. `go tool pprof -addresses` still tells the blocks apart.

## Instruction level

```console
$ go tool pprof -top -addresses cpu.pb.gz
     0.33s 25.48%  00005642a7661635 NativeAotSample.Work.IsPrime .../publish/NativeAotSample
```

`-disasm` needs the binary with its symbols: publish with `-p:StripSymbols=false` (the default puts them into a separate `.dbg` file, which has no code). The `pprof` binary of github.com/google/pprof (`go install github.com/google/pprof@latest`) showed the annotated instructions with source lines; `go tool pprof` of Go 1.24 printed the routine but no instructions.

```console
$ pprof -disasm 'IsPrime' cpu.pb.gz
         .          .      9f633: idivl	%ecx
     299ms      299ms      9f635: testl	%edx, %edx
      71ms       71ms      9f639: incl	%ecx                               ;NativeAotSample_Work__IsPrime Program.cs:44
```

## How it works

- `perf_event_open` on every thread of the process (`/proc/self/task`), as a software task-clock event: the kernel interrupts a thread after each 1 ms of its own CPU time (the SampleProfiler's period) and writes the instruction pointer and the user-space call chain into a ring buffer mapped into the process. A reader thread drains the buffers every 10 ms and looks for new threads every 100 ms.
- The task clock is a software event, so it works in VMs and containers without a hardware PMU, and its period is in nanoseconds.
- Names: `/proc/self/maps` (read during the recording, so code unmapped before the end is still known), then `NativeCode.Register`, the perf map, and the ELF symbols of each mapped file. For a NativeAOT app the symbols come from `<app>.dbg` next to the binary (found through `.gnu_debuglink`). ILC symbols (`S_P_CoreLib_System_Collections_Generic_List_1<Int32>__Add`) become C#-like names (`System.Collections.Generic.List<Int32>.Add`); the raw symbol is kept as the function's system name.
- The OS-specific part is only the sampler (raw addresses per thread). Symbols and the pprof writer are shared, so Windows (ETW, or thread suspension and `RtlVirtualUnwind`) and macOS (Mach `thread_get_state` and frame pointers) can be added beside it.

## Permissions

User-space sampling of your own process is allowed with `kernel.perf_event_paranoid` 2 or lower, the upstream default. When it is refused, `Pprof.Start` throws `ProfilerUnavailableException` with the reason and the fix (the endpoints answer 503 with it):

- `kernel.perf_event_paranoid` above 2 (Debian and Ubuntu ship kernels where 3 or 4 blocks everyone): `sudo sysctl kernel.perf_event_paranoid=2`, or give the process `CAP_PERFMON`.
- Containers: the default seccomp profile of Docker blocks `perf_event_open`. Run with `--cap-add PERFMON` (Kubernetes: `securityContext.capabilities.add: [PERFMON]`) or a seccomp profile that allows it.
- Off Linux, the OS sampler is not available yet: under NativeAOT the cpu and wall profiles are refused with `ProfilerUnavailableException`.

## Limitations

- **Linux only** for now. Tested on x64; arm64 has the syscall numbers but is not tested yet.
- **Call stacks follow frame pointers.** .NET code (JIT and NativeAOT) keeps them. Code without them loses its callers: a leaf of generated code that does not push `rbp` / `x29` shows its caller's caller, and libraries built with `-fomit-frame-pointer` cut the stack. Make generated blocks keep the frame pointer (`push rbp; mov rbp, rsp` ... `pop rbp; ret`), as the sample does.
- User space only (no kernel frames), CPU time only (no wall clock).
- Threads that exist at start are opened one by one; threads started later inherit the events (one buffer per CPU), so a short-lived thread is sampled too.
- No source lines in the profile yet (DWARF is not read); `-disasm` gets them from the binary. Methods inlined by ILC show as their caller.
- The name guess turns every `_` in a type name into `.` (ILC writes both as `_`).
- Under JIT, the OS sampler asks the runtime for `/tmp/perf-<pid>.map` at start (as `DOTNET_PerfMapEnabled=1` does), so JIT methods get perf-map names such as `void [App] Check::Run[QuickJitted]`. If that fails they show as `[memfd:doublemapper]`. The default `CpuSampler.Runtime` gives better names under JIT.
- Under JIT, the OS sampler can lose frames: the frame-pointer chain through tier-0/OSR code and through the runtime's own native code (`libcoreclr.so`, stripped) is not always intact. A wait inside `Monitor.Enter` under JIT may show without its managed callers in the block profile; the mutex profile (EventPipe) covers locks under JIT.
- Under JIT, the runtime-sampled cpu profile (the default) counts a thread as on CPU while it is runnable, also when it is preempted: with more busy threads than cores it shows more than the kernel's CPU time. `CpuSampler.Os` counts real CPU time.
- The wall profile under NativeAOT counts every thread the runtime knows, also the profiler's own threads (the perf reader, the diagnostics socket loop). The AOT SampleProfiler does not say whether a thread was running, so there is no runtime-sampled cpu profile under AOT; the OS sampler gives it.
- The overhead is not measured yet. One ring buffer of 128 KB per CPU and one file descriptor per thread and CPU.

## Accuracy

`samples/ProfileCheck` runs threads with a known workload (spin 1000 ms, spin 500 ms, sleep 1000 ms, hold a lock 600 ms, wait for it) and writes what the kernel says each thread used (`/proc/thread-self/stat`) next to the profiles; `scripts/smoke.sh` checks that each profile is within 15% of it. On a 4-vCPU Linux VM (.NET 10):

| | cpu (vs kernel user time) | wall (vs elapsed) | block (vs elapsed) |
|---|---|---|---|
| NativeAOT | spin 991 / 990 ms, lock holder 590 / 580 ms | sleep 999.8 / 1000, lock waiter 597 / 596 | sleep 1000.2 / 1000, lock waiter 596.6 / 596 |
| JIT (default) | over-counts preempted time (see above) | sleep 1000.2 / 1001, lock waiter 599.8 / 600 | sleep 1000.1 / 1001 |

The runtime's SampleProfiler fires every ~1.2–1.4 ms, not every 1 ms; each sample is weighted by the time to the thread's next sample, so wall time adds up.
