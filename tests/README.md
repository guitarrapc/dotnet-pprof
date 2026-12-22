# Tests

`DotNetPprof.Tests` checks the parts that read or write binary formats, each against an independent source, and the behavior of a recording:

| Part | Checked against |
|---|---|
| pprof writer (`ProfileBuilder`, `ProtoWriter`) | pprof's own `profile.proto`, compiled by protoc (`Proto/profile.proto`) |
| ELF reader | fixtures built by `Fixtures/elf/build.sh` and what `nm` and `readelf` say about them |
| DWARF line tables | what `addr2line` says about the fixtures |
| jitdump reader | records written per the perf jitdump spec, and the jitdump the runtime writes (Linux) |
| nettrace reader | TraceEvent, on a trace recorded from the test process: the same events, payloads and stacks |
| ReadyToRun DebugInfo | System.Private.CoreLib (precompiled in the shared framework) |
| x64 / arm64 call and stub decoders | instructions written into memory and decoded in place (Linux, both architectures on any machine) |
| durations, lock waits, samplers that run together (`TrustTests.cs`) | a clock, on workloads with a known length |
| names, symbol tables, `NativeCode` epochs, sample sets, perf event names and periods | expected values |
| start, stop, cancel and failed writes; quality; the HTTP endpoints; BenchmarkDotNet file names | expected behavior |

```sh
dotnet test tests/DotNetPprof.Tests -c Release
```

`global.json` selects Microsoft.Testing.Platform for `dotnet test` (xunit v3). The end-to-end check, which records
real profiles and opens them with `go tool pprof`, is `scripts/smoke.sh`.
