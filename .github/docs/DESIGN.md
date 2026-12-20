# dotnet-pprof Design

## About this document

Use these principles to make decisions about dotnet-pprof's specifications, architecture, implementation plans, and implementation. The user-facing behavior of each feature is documented in [docs/](../../docs/): [reference.md](../../docs/reference.md) for each entry point and every known limitation, and [native.md](../../docs/native.md) for the OS sampler and NativeAOT.

When you propose a change, cite the relevant `DP-*` IDs. State the decisions that follow from those principles. If principles conflict or you cannot follow a principle, document the trade-off and the reason in the pull request and in the limitations of the relevant document.

Apply only the principles that relate to the change.

## What is dotnet-pprof?

dotnet-pprof profiles .NET apps in process and writes the profiles in the pprof format (profile.proto), so that `go tool pprof` opens them as it opens Go's: `top`, `list`, flame graphs, `-diff_base`. One line in C# starts a recording: `Pprof.Start` for a console app (like `runtime/pprof`), `MapPprof` for ASP.NET Core (like `net/http/pprof`), and `[PprofDiagnoser]` for BenchmarkDotNet (like `go test -cpuprofile`).

It records cpu, wall, block (off-CPU), allocs, mutex, heap, and perf events such as cycles, cache and TLB misses, and page faults. The same code works under JIT and NativeAOT.

dotnet-pprof aims for values that match what the kernel and the clock measured, an overhead low enough for production, and a single package that works with NativeAOT and trimming.

## Principles

### 1. Profile with one line (DP-ONE-LINE)

A user starts profiling with one line of C# and opens the result with `go tool pprof`. The defaults give a useful profile without configuration, without an external tool, and without restarting the app with special settings.

Follow the shape of Go's pprof APIs, so that users who know Go's tools can use dotnet-pprof without learning anything new. Write only standard profile.proto that `go tool pprof` and github.com/google/pprof read as they are. Do not require a custom viewer or a conversion step.

Add an option only for something that the defaults cannot decide, such as where to write the files or which perf event to record. Name options after what the user wants to see.

### 2. Use the same API under JIT and NativeAOT (DP-SAME-API)

`Pprof.Start`, `MapPprof`, `/debug/pprof/*` and their options are identical under JIT and NativeAOT. dotnet-pprof chooses the backend inside, according to the runtime, the OS, and what the kernel permits.

Do not add a separate entry point, package, or option that only NativeAOT users must use. A profile kind that a backend cannot provide is refused at the start with `ProfilerUnavailableException` (503 on the endpoints), which states the reason. It is not hidden behind a different API.

A project with `PublishAot=true` behaves like NativeAOT under `dotnet run` too, so the profile in development shows what the AOT build does. Judge NativeAOT apps by profiles of the AOT build, not of a JIT run of the same code.

### 3. Report correct values (DP-ACCURATE)

Accuracy is non-negotiable. A profile that is easy to take but shows wrong values is worse than no profile.

The values must match an independent reference: the CPU time that the kernel reports for each thread, the elapsed time of the clock, and the counts of a counting perf event. Verify this by measurement, not by reasoning:

- `samples/ProfileCheck` runs threads with a known workload, and `scripts/smoke.sh` checks that cpu, wall and block are within 15% of the kernel and the clock under JIT and NativeAOT. In practice they are within about 2%.
- `scripts/check-events.sh` checks each perf event against the kernel's own count. The tested events are within 1.6%.
- Unit tests check each binary format against an independent source (protoc, `nm`, `readelf`, TraceEvent).

Prefer the OS to the runtime as the source of time. The runtime's SampleProfiler counts a thread as running while it waits for a core, so it is used only where the OS sampler cannot run. A change that makes a value less accurate is a regression, even if it makes the profile faster or easier to take.

### 4. Refuse rather than mislead (DP-NO-SILENT-ERROR)

When dotnet-pprof cannot give correct data, it refuses or fails with the reason and the fix. It does not write a profile that looks correct but is not. Examples in the current code:

- A profile that lost more than 1% of its records is not written. `Stop` throws `ProfileDataLostException` with the numbers.
- An event profile that the kernel throttled is not written, with the advice to raise the period.
- JIT profiling by the OS without method names (`DOTNET_EnableDiagnostics=0`) is refused.
- A start whose file descriptors would leave less than a quarter of `ulimit -n` for the app is refused.
- Hardware events without a PMU, and allocs, mutex and heap under NativeAOT, are refused at the start.
- A profile that failed leaves no file, so that an older file at its path is not taken for this recording.

When dotnet-pprof falls back to a less accurate source, the profile says so in its comments: `APPROXIMATE cpu: ... because <reason>`. When a part of a value is known but cannot be attributed, show it as its own frame rather than drop it (`[kernel, not sampled]`, `[truncated]`), so the total stays correct.

### 5. Keep the overhead low enough for production (DP-LOW-OVERHEAD)

dotnet-pprof is meant to run in production, so a recording must not change the behavior it measures. Measure the cost of a recording with `benchmarks/Overhead` (slowdown, extra CPU, bytes allocated, cost of the stop), with the micro benchmarks in `benchmarks/DotNetPprof.Benchmarks`, and by profiling dotnet-pprof with itself (`dogfood`). Measure before and after each change to a hot path.

The OS-sampled profiles currently cost about 2–3% of throughput on a busy machine. When an approach costs much more, find another source rather than accept it: the wall profile moved from the SampleProfiler (22% under JIT, 42% under NativeAOT) to the OS (about 3%) for this reason.

Optimization has a stopping point. Check whether further reductions justify the added complexity before you continue.

### 6. Never break the app (DP-APP-SAFE)

A profiler must not crash the app or change its exit code. Errors happen at the start, where the caller asks for a profile and can handle the exception, or at an explicit `Stop`. The `ProcessExit` safety net writes the files after `Environment.Exit` and swallows every error, reporting it on stderr. The endpoints answer 409 while another profile runs and 503 when profiling is unavailable.

Check resource limits before you use the resources (file descriptors, ring buffers), not after the app has run out of them.

### 7. Ship a single package that is NativeAOT and trim compatible (DP-ONE-PACKAGE)

The core is one package, `DotNetPprof`, for JIT and NativeAOT on every OS. It is `IsAotCompatible`, and an AOT app that references it publishes without trim or AOT warnings. Code that does not work under AOT (TraceEvent's `TraceLog`) must be unreachable under AOT, so the trimmer removes it.

Framework integrations (`DotNetPprof.AspNetCore`, `DotNetPprof.BenchmarkDotNet`) are thin packages, so that the core does not depend on those frameworks. Split the core only if per-OS native binaries become necessary.

Keep dependencies to a minimum. Add one only if it works with NativeAOT and trimming. Write small readers and writers for the formats instead (protobuf, ELF, DWARF, jitdump, nettrace, ReadyToRun).

### 8. Sample with the OS first (DP-OS-SAMPLER)

The OS sees every thread and all code: managed code, the kernel, native libraries, and code generated at run time into memfd or anonymous memory. It works the same under JIT and NativeAOT. So the time profiles (cpu, wall, block) and the event profiles come from the OS where it can sample. On Linux this is `perf_event_open` on the process's own threads, in process, with no external tool.

The OS-specific part is only `ISampleSource`, which returns raw addresses per thread. Symbols, source lines, and the pprof writer are shared. Add Windows and macOS samplers behind this seam. EventPipe is the fallback for time where the OS sampler cannot run, and the source of runtime events (allocs, mutex, heap).

Keep the address of every frame, so that `-addresses` and `-disasm` work at the instruction level.

## Scope and non-goals

- dotnet-pprof profiles the process that it runs in (the benchmark process for BenchmarkDotNet). Attaching to other processes and system-wide profiling are out of scope.
- It does not provide its own viewer. pprof's tools are the UI.
- It does not replace `perf` for kernel-level analysis or for the details of the PMU (see below).
- `heap` shows where live objects were allocated, not who holds them. Use `dotnet-gcdump` for the retention graph.

## Known limits

These limits come from the runtime or the platform. dotnet-pprof states them in [docs/reference.md](../../docs/reference.md#known-limitations) and refuses rather than guess (DP-NO-SILENT-ERROR).

- **allocs, mutex and heap under NativeAOT** are not possible on .NET 10: the AOT runtime records those events without call stacks, the type name of an allocation is `NULL`, and turning on its stack walk crashed the process.
- **Windows and macOS have no OS sampler yet.** There the cpu profile comes from the SampleProfiler and is marked `APPROXIMATE`. Under NativeAOT, cpu and wall are refused there.
- **Framework ReadyToRun code has no source lines**, because its PDBs are not on disk. App ReadyToRun code gets lines from the image's DebugInfo.
- **`libcoreclr.so` and `libclrjit.so` are stripped**, so the runtime's own native code shows as `[libcoreclr.so]`.
- **Call stacks follow frame pointers.** Code without them loses its callers. Callers hidden by calls through a register (virtual, interface, delegate) cannot be restored.
- **The kernel's own functions are not resolved**; kernel time is one `[kernel]` frame.
- **allocs, mutex and heap record for a duration.** They are not snapshots, because the runtime does not record them all the time.
- **Inlined methods** are guessed from the call site under JIT, without lines.

## Relationship to perf (cs-linux, wasm2cs)

Users who generate native code at run time (for example a dynamic recompiler that writes blocks into memfd) and ship NativeAOT apps also use `perf`. dotnet-pprof aims to cover the common questions from inside the app, under the same API (DP-ONE-LINE, DP-SAME-API):

- The OS sampler records generated code in memfd and anonymous memory. `NativeCode.Register` (or `/tmp/perf-<pid>.map`) names the blocks; unnamed code keeps its address and its mapping's name.
- Under NativeAOT, the profile is of the AOT build itself, with C#-like names from the ELF symbols and lines from DWARF.
- `-addresses` keeps each instruction, and with `CodeDirectory` set, `-disasm` shows JIT code and memfd code too.
- `PprofOptions.Event` records cycles, instructions, cache and TLB misses, and page faults, checked against the kernel's counts.
- allocs profiles show where the C# side allocates under JIT (for example an emitter), and `-diff_base` compares two runs.

`perf` remains the better tool for: the kernel's own functions, other processes and the whole system, precise sampling (PEBS/IBS, `:pp`, which dotnet-pprof does not set) and branch records (LBR), stacks of code without frame pointers (`--call-graph dwarf`), and `perf annotate` / `perf stat` workflows. dotnet-pprof does not try to reproduce these. When a user's question needs them, say so and point to `perf`.

---

## 日本語版

この文書は、dotnet-pprofの仕様、アーキテクチャ、実装計画、実装を判断するための上位原則です。個々の機能の利用者から見た振る舞いは[docs/](../../docs/)に記録します。エントリポイントごとの詳細と既知の制限は[reference.md](../../docs/reference.md)に、OSサンプラーとNativeAOTについては[native.md](../../docs/native.md)にあります。

変更を提案するときは、関係する`DP-*`IDと、その原則から導かれる判断を明示します。原則間に競合がある場合や、原則に従えない場合は、暗黙に例外を作らず、トレードオフと理由をPull Requestと該当するドキュメントの制限事項に記録します。

関係する原則だけを適用します。

## dotnet-pprofとは

dotnet-pprofは、.NETアプリをプロセス内でプロファイルし、pprof形式（profile.proto）で書き出すライブラリです。Goのプロファイルと同じように`go tool pprof`で開けます。`top`、`list`、フレームグラフ、`-diff_base`がそのまま使えます。C#の1行で記録を始めます。コンソールアプリは`Pprof.Start`（`runtime/pprof`相当）、ASP.NET Coreは`MapPprof`（`net/http/pprof`相当）、BenchmarkDotNetは`[PprofDiagnoser]`（`go test -cpuprofile`相当）です。

cpu、wall、block（オフCPU）、allocs、mutex、heapに加え、cycles、キャッシュミス、TLBミス、ページフォールトなどのperfイベントを記録します。同じコードがJITでもNativeAOTでも動きます。

カーネルや時計の計測と一致する値、本番で使える低いオーバーヘッド、NativeAOTとトリミングで動く単一パッケージを追求します。

## 原則

### 1. 1行でプロファイルできる（DP-ONE-LINE）

C#の1行でプロファイルを始め、結果を`go tool pprof`で開けます。既定のままで、設定も外部ツールも、特別な設定でのアプリ再起動もなしに、役に立つプロファイルが取れます。

GoのpprofのAPIの形に合わせ、Goのツールを知っている人が新しく覚えることなく使えるようにします。`go tool pprof`とgithub.com/google/pprofがそのまま読める標準のprofile.protoだけを書き出します。独自のビューアや変換の手順を必要にしません。

オプションは、既定では決められないこと（ファイルの書き出し先、記録するperfイベントなど）に限ります。名前は利用者が何を見たいかから付けます。

### 2. JITとNativeAOTで同じAPI（DP-SAME-API）

`Pprof.Start`、`MapPprof`、`/debug/pprof/*`とそのオプションは、JITとNativeAOTで同一です。バックエンドは、ランタイム、OS、カーネルが許すことに応じてdotnet-pprofの内部で選びます。

NativeAOTの利用者だけが使わなければならない別のエントリポイント、パッケージ、オプションは作りません。あるバックエンドで提供できないプロファイルの種類は、開始時に理由を添えて`ProfilerUnavailableException`（エンドポイントでは503）で拒否します。別のAPIの陰に隠しません。

`PublishAot=true`のプロジェクトは`dotnet run`でもNativeAOTと同じに動くので、開発中のプロファイルがAOTビルドの挙動を示します。NativeAOTアプリは、同じコードのJIT実行ではなく、AOTビルドのプロファイルで判断します。

### 3. 正しい値を出す（DP-ACCURATE）

正確さは譲れません。手軽に取れても値が間違っているプロファイルは、プロファイルがないより悪いものです。

値は独立した基準と一致しなければなりません。基準は、カーネルが報告するスレッドごとのCPU時間、時計の経過時間、カウンティングモードのperfイベントの数です。推論ではなく実測で確かめます。

- `samples/ProfileCheck`が既知の負荷を持つスレッドを動かし、`scripts/smoke.sh`がcpu、wall、blockがJITとNativeAOTでカーネルと時計の15%以内にあることを確認します。実際には約2%以内です。
- `scripts/check-events.sh`が各perfイベントをカーネル自身の数と比べます。検証したイベントは1.6%以内です。
- 単体テストは、各バイナリ形式を独立した実装（protoc、`nm`、`readelf`、TraceEvent）と比べます。

時間の出どころは、ランタイムよりOSを優先します。ランタイムのSampleProfilerは、コアを待っている間もスレッドを実行中と数えるので、OSサンプラーが動かない場所でだけ使います。値の正確さを下げる変更は、プロファイルが速く、手軽になるとしても退行です。

### 4. 誤解させるより拒否する（DP-NO-SILENT-ERROR）

正しいデータを出せないとき、dotnet-pprofは理由と対処を示して拒否するか失敗します。正しく見えて正しくないプロファイルは書きません。現在のコードでの例です。

- 記録の1%を超えて失ったプロファイルは書きません。`Stop`が数値を添えて`ProfileDataLostException`を投げます。
- カーネルがサンプリングを間引いた（throttle）イベントプロファイルは書かず、periodを上げるよう案内します。
- メソッド名なしのJITのOSプロファイル（`DOTNET_EnableDiagnostics=0`）は拒否します。
- ファイルディスクリプタが`ulimit -n`の4分の1未満しかアプリに残らない開始は拒否します。
- PMUのない環境でのハードウェアイベント、NativeAOTでのallocs、mutex、heapは開始時に拒否します。
- 失敗したプロファイルはファイルを残しません。同じパスの古いファイルを今回の記録と取り違えないためです。

精度の低い出どころにフォールバックしたときは、プロファイルのコメントにそう書きます（`APPROXIMATE cpu: ... because <reason>`）。値の一部が、量はわかるが割り当て先がわからないときは、捨てずに独立したフレームとして示し（`[kernel, not sampled]`、`[truncated]`）、合計を正しく保ちます。

### 5. 本番で使えるオーバーヘッド（DP-LOW-OVERHEAD）

dotnet-pprofは本番で動かすためのものなので、記録が計測対象の挙動を変えてはいけません。記録のコストは、`benchmarks/Overhead`（スループットの低下、余分なCPU、割り当てたバイト数、停止のコスト）、`benchmarks/DotNetPprof.Benchmarks`のマイクロベンチマーク、dotnet-pprof自身によるプロファイル（`dogfood`）で計測します。ホットパスを変えるときは、変更の前後で計測します。

OSでサンプルするプロファイルのコストは、現在、忙しいマシンでスループットの約2～3%です。ある方式のコストがずっと大きいときは、それを受け入れず別の出どころを探します。wallプロファイルをSampleProfiler（JITで22%、NativeAOTで42%）からOS（約3%）に移したのはこのためです。

最適化には止めどころがあります。さらなる削減が複雑さに見合うかを先に確認します。

### 6. アプリを壊さない（DP-APP-SAFE）

プロファイラーは、アプリをクラッシュさせたり、終了コードを変えたりしてはいけません。エラーは、呼び出し側がプロファイルを求めて例外を扱える開始時か、明示的な`Stop`で起こします。`ProcessExit`の安全網は`Environment.Exit`の後でもファイルを書き、すべてのエラーを握りつぶしてstderrに報告します。エンドポイントは、別のプロファイルの実行中は409、プロファイルできないときは503を返します。

リソースの上限（ファイルディスクリプタ、リングバッファ）は、使い切った後ではなく、使う前に確認します。

### 7. NativeAOTとトリミングに対応した単一パッケージ（DP-ONE-PACKAGE）

コアは、JITとNativeAOT、すべてのOSに対して1つのパッケージ`DotNetPprof`です。`IsAotCompatible`であり、これを参照するAOTアプリはトリミングとAOTの警告なしにpublishできます。AOTで動かないコード（TraceEventの`TraceLog`）は、AOTでは到達不能にしてトリマーに削除させます。

フレームワーク連携（`DotNetPprof.AspNetCore`、`DotNetPprof.BenchmarkDotNet`）は薄いパッケージに分け、コアがそれらのフレームワークに依存しないようにします。コアを分割するのは、OSごとのネイティブバイナリが必要になったときだけです。

依存パッケージは最小に保ちます。依存を足すときは、NativeAOTとトリミングで動くことを条件にします。代わりに、形式ごとの小さなリーダーとライター（protobuf、ELF、DWARF、jitdump、nettrace、ReadyToRun）を書きます。

### 8. OSのサンプラーを優先する（DP-OS-SAMPLER）

OSは、すべてのスレッドとすべてのコードを見ます。マネージドコード、カーネル、ネイティブライブラリ、memfdや匿名メモリに実行時に生成されたコードです。JITでもNativeAOTでも同じに動きます。そのため、時間のプロファイル（cpu、wall、block）とイベントのプロファイルは、OSがサンプルできる場所ではOSから取ります。Linuxでは、外部ツールなしに、プロセス内から自分のスレッドに`perf_event_open`します。

OSに依存する部分は、スレッドごとの生のアドレスを返す`ISampleSource`だけです。シンボル、ソース行、pprofの書き出しは共通です。WindowsとmacOSのサンプラーは、この境界の後ろに追加します。EventPipeは、OSサンプラーが動かない場所での時間のフォールバックであり、ランタイムイベント（allocs、mutex、heap）の出どころです。

すべてのフレームのアドレスを保ち、`-addresses`と`-disasm`で命令単位まで見られるようにします。

## 対象範囲と対象外

- dotnet-pprofがプロファイルするのは、自身が動くプロセスです（BenchmarkDotNetではベンチマークのプロセス）。他のプロセスへのアタッチやシステム全体のプロファイルは対象外です。
- 独自のビューアは提供しません。pprofのツールがUIです。
- カーネルレベルの分析やPMUの詳細について`perf`を置き換えるものではありません（後述）。
- `heap`は、生きているオブジェクトがどこで割り当てられたかを示し、誰が保持しているかは示しません。保持グラフには`dotnet-gcdump`を使います。

## 既知の制限

ランタイムやプラットフォームに由来する制限です。dotnet-pprofはこれらを[docs/reference.md](../../docs/reference.md#known-limitations)に明記し、推測せずに拒否します（DP-NO-SILENT-ERROR）。

- **NativeAOTでのallocs、mutex、heap**は、.NET 10では実現できません。AOTランタイムはこれらのイベントをコールスタックなしで記録し、割り当ての型名は`NULL`で、スタックウォークを有効にするとプロセスがクラッシュしました。
- **WindowsとmacOSにはまだOSサンプラーがありません。** そこではcpuプロファイルはSampleProfilerから取り、`APPROXIMATE`と記します。NativeAOTでは、そこでのcpuとwallは拒否します。
- **フレームワークのReadyToRunコードにはソース行がありません。** PDBがディスクにないためです。アプリのReadyToRunコードは、イメージのDebugInfoから行を得ます。
- **`libcoreclr.so`と`libclrjit.so`はstripされている**ため、ランタイム自身のネイティブコードは`[libcoreclr.so]`と表示されます。
- **コールスタックはフレームポインタをたどります。** フレームポインタのないコードは呼び出し元を失います。レジスタ経由の呼び出し（virtual、interface、delegate）で隠れた呼び出し元は復元できません。
- **カーネル内の関数は解決しません。** カーネルの時間は1つの`[kernel]`フレームです。
- **allocs、mutex、heapは期間を区切って記録します。** ランタイムが常時記録していないため、スナップショットではありません。
- **インライン化されたメソッド**は、JITでは呼び出し箇所から推測し、行番号はありません。

## perfとの関係（cs-linux、wasm2cs）

実行時にネイティブコードを生成する（たとえば、ブロックをmemfdに書き出す動的リコンパイラ）NativeAOTアプリの利用者は、`perf`も使います。dotnet-pprofは、よくある問いに、アプリの中から同じAPIで答えることを目指します（DP-ONE-LINE、DP-SAME-API）。

- OSサンプラーは、memfdや匿名メモリの生成コードを記録します。ブロックには`NativeCode.Register`（または`/tmp/perf-<pid>.map`）で名前を付けます。名前のないコードは、アドレスとマッピング名を保ちます。
- NativeAOTでは、AOTビルドそのもののプロファイルを、ELFシンボルからのC#風の名前とDWARFからの行番号付きで取れます。
- `-addresses`は命令ごとに値を保ち、`CodeDirectory`を設定すれば、JITコードとmemfdのコードも`-disasm`で見られます。
- `PprofOptions.Event`は、cycles、instructions、キャッシュミス、TLBミス、ページフォールトを記録します。値はカーネルのカウントで検証済みです。
- allocsプロファイルは、JITでC#側がどこで割り当てるか（たとえばemitter）を示し、`-diff_base`で2回の実行を比べられます。

次の用途では`perf`のほうが適しています。カーネル内の関数、他のプロセスやシステム全体、精密サンプリング（PEBS/IBS、`:pp`。dotnet-pprofは設定しません）や分岐記録（LBR）、フレームポインタのないコードのスタック（`--call-graph dwarf`）、`perf annotate`や`perf stat`を使う作業です。dotnet-pprofはこれらを再現しようとはしません。利用者の問いにそれらが必要なときは、そう伝えて`perf`を案内します。
