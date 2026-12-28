# dotnet-pprof Design

## About this document

Use these principles when defining dotnet-pprof's specifications and architecture, planning changes, and writing code. The [docs/](../../docs/) directory describes each feature from the user's perspective. See [reference.md](../../docs/reference.md) for each entry point and [native.md](../../docs/native.md) for the OS sampler and NativeAOT. The [README](../../README.md#limitations) lists known limitations.

When proposing a change, cite the relevant `DP-*` IDs and state which decisions follow from those principles. If principles conflict or you cannot follow one, make the exception explicit. Document the trade-off and your reasons in both the pull request and the limitations section of the relevant document.

Apply only the principles relevant to the change.

## What is dotnet-pprof?

dotnet-pprof is a library for in-process profiling of .NET apps. It writes profiles in the pprof format (`profile.proto`). You can open them with `go tool pprof` just like Go profiles. Features such as `top`, `list`, flame graphs, and `-diff_base` work as usual. The goal is to simplify profiling by letting users start recording with one line of C# under both JIT and NativeAOT.

It records `cpu`, `wall`, `block` (off-CPU), `allocs`, `mutex`, and `heap`.

## Principles

### 1. Start profiling with one line of C# (DP-ONE-LINE)

Users can start profiling with one line of C# and open the result with `go tool pprof`. The defaults produce a useful profile without configuration, external tools, or an app restart with special settings.

Follow Go's pprof API conventions so users familiar with Go's tools can use dotnet-pprof without learning new conventions. Write only standard `profile.proto` files that `go tool pprof` and `github.com/google/pprof` can read directly. Never require a custom viewer or a conversion step.

Add an option only when no single default works. An example is the output path of a profile. Name options after what users want to see.

### 2. Use the same API under JIT and NativeAOT (DP-SAME-API)

`Pprof.Start`, `MapPprof`, `/debug/pprof/*`, and their options are identical under JIT and NativeAOT. dotnet-pprof selects the backend internally based on the runtime, the OS, and what the kernel allows.

If the backend cannot provide the requested profile type, dotnet-pprof rejects the request at the start of profiling. It throws `ProfilerUnavailableException` with the reason. HTTP endpoints return 503 with the reason.

Projects with `PublishAot=true` behave like NativeAOT even under `dotnet run`. Profiles taken during development therefore reflect the AOT build's behavior. Always assess NativeAOT apps using profiles of the AOT build. A JIT run of the same code is no substitute.

### 3. Report accurate values (DP-ACCURATE)

Users can trust a profile only if its values are accurate. Never use an inaccurate profile, however easy it is to collect.

Profile values must match independent references. Use the kernel's per-thread CPU times, and elapsed time from a clock. Verify the match through direct measurement. Reasoning alone is insufficient. Prefer the OS sampler.

For timing data, prefer the OS over the runtime. Any loss of accuracy is a regression, even if profiling becomes faster or easier.

### 4. Avoid misleading users (DP-NO-SILENT-ERROR)

If dotnet-pprof cannot produce accurate data, it rejects the request or fails the recording. It explains why and how to resolve the problem. It never writes a profile that looks accurate but contains incorrect values.

When a source cannot measure something, dotnet-pprof takes it from one that can (the runtime's sampler knows where a thread was, the OS how much CPU it used) and says in the profile's comments what is still not exact. A profile is marked degraded when a reader could draw a wrong conclusion from it: something could not be measured in that recording, a better source was refused (with the reason and the fix), or its source can put the functions in the wrong order, as the runtime's sampler does (`APPROXIMATE cpu: ...`). That holds also where the user can do nothing about it, such as on Windows; the message then says so, says which values are right, and names a tool that can answer. If dotnet-pprof cannot attribute a known portion of a value, it preserves that portion in a separate frame. Frames such as `[kernel, not sampled]` and `[truncated]` keep totals accurate.

### 5. Keep overhead low (DP-LOW-OVERHEAD)

We design dotnet-pprof for production use. Recording must never change the behavior it measures. Measure the cost of recording. For every change to a hot path, measure that cost before and after the change. If an approach costs substantially more than others, seek another data source.

Before optimizing further, decide whether the expected savings justify the added complexity.

### 6. Never break the app (DP-APP-SAFE)

The profiler must never crash the app or change its exit code. Raise exceptions only when the caller starts profiling, so the caller can handle them. `Stop` and `Dispose` never throw. They report each failed profile in `PprofResult` and on stderr. The `ProcessExit` handler writes profiles even when the app calls `Environment.Exit`. It catches all errors and reports them to stderr without rethrowing them. HTTP endpoints return 409 if another recording is in progress and 503 if profiling is unavailable.

Verify resource limits before using resources such as file descriptors and ring buffers.

## Scope and non-goals

- dotnet-pprof profiles only its own process. For BenchmarkDotNet, this is the benchmark process. Attaching to other processes and system-wide profiling are out of scope.
- dotnet-pprof has no viewer of its own. The pprof tools provide the user interface.
- dotnet-pprof does not replace `perf` for kernel-level analysis or detailed PMU data. See [Relationship to `perf`](../../docs/usage.md#relationship-to-perf).
- The `heap` profile shows where the app allocated live objects. It does not show what keeps them alive. Use `dotnet-gcdump` to view the retention graph.

---

## 日本語版

この文書は、dotnet-pprofの仕様、アーキテクチャ、実装計画、実装を判断するための上位原則です。個々の機能の利用者から見た振る舞いは[docs/](../../docs/)に記録します。エントリポイントごとの詳細は[reference.md](../../docs/reference.md)に、OSサンプラーとNativeAOTについては[native.md](../../docs/native.md)に、既知の制限は[README](../../README.md#limitations)にあります。

変更を提案するときは、関係する`DP-*`IDと、その原則から導かれる判断を明示します。原則間に競合がある場合や、原則に従えない場合は、暗黙に例外を作らず、トレードオフと理由をPull Requestと該当するドキュメントの制限事項に記録します。

関係する原則だけを適用します。

## dotnet-pprofとは

dotnet-pprofは.NETアプリをプロセス内でプロファイルし、pprof形式（profile.proto）で書き出すライブラリです。Goのプロファイルと同じように`go tool pprof`で開けます。`top`、`list`、フレームグラフ、`-diff_base`がそのまま使えます。JITでもNativeAOTでもC#コード1行で記録を始められるようにし、プロファイリングの難易度を下げることを目指します。

cpu、wall、block（オフCPU）、allocs、mutex、heapを記録します。

## 原則

### 1. 1行でプロファイルできる（DP-ONE-LINE）

C#の1行でプロファイルを始め、結果を`go tool pprof`で開けます。既定のままで、設定も外部ツールも、特別な設定でのアプリ再起動もなしに、役に立つプロファイルが取れます。

GoのpprofのAPIの形に合わせ、Goのツールを知っている人が新しく覚えることなく使えるようにします。`go tool pprof`とgithub.com/google/pprofがそのまま読める標準のprofile.protoだけを書き出します。独自のビューアや変換の手順を必要にしません。

オプションは、既定では決められないこと（ファイルの書き出し先など）に限ります。名前は利用者が何を見たいかから付けます。

### 2. JITとNativeAOTで同じAPI（DP-SAME-API）

`Pprof.Start`、`MapPprof`、`/debug/pprof/*`とそのオプションは、JITとNativeAOTで同一です。バックエンドは、ランタイム、OS、カーネルが許すことに応じてdotnet-pprof内部で選びます。

あるバックエンドで提供できないプロファイルの種類は、開始時に理由を添えて`ProfilerUnavailableException`（エンドポイントでは503）で拒否します。

`PublishAot=true`のプロジェクトは`dotnet run`でもNativeAOTと同じに動くので、開発中のプロファイルがAOTビルドの挙動を示します。NativeAOTアプリは、同じコードのJIT実行ではなくAOTビルドのプロファイルで判断します。

### 3. 正しい値を出す（DP-ACCURATE）

正しい値を出すことでのみ信頼は得られます。手軽に取れても値が間違っているプロファイルは用いません。

値は独立した基準と一致しなければなりません。基準は、カーネルが報告するスレッドごとのCPU時間と、時計の経過時間です。推論ではなく実測で確かめます。OSのサンプラーを優先します。

時間の参照元は、ランタイムよりOSを優先します。値の正確さを下げる変更は、プロファイルが速く、手軽になるとしても退行です。

### 4. 誤解させない（DP-NO-SILENT-ERROR）

正しいデータを出せないとき、dotnet-pprofは理由と対処を示して拒否するか失敗します。正しく見えて正しくないプロファイルは書きません。

ある出どころで測れないものは、測れる出どころから取ります（スレッドがどこにいたかは .NET ランタイムのサンプラー、CPU をどれだけ使ったかは OS）。それでも正確でない点はプロファイルのコメントに書きます。劣化の印は、読んだ人が誤った結論を出しうるときに付けます。その記録で測れなかったものがあるとき、より良い出どころを拒否されたとき（理由と対処つき）、ランタイムのサンプラーのように、出どころが関数の順位を取り違えうるとき（`APPROXIMATE cpu: ...`）です。Windows のように利用者が解消できない場合も同じで、メッセージに、解消できないこと、正しい値はどれか、代わりに使える道具を書きます。値の一部が、量はわかるが割り当て先がわからないときは、捨てずに独立したフレームとして示し（`[kernel, not sampled]`、`[truncated]`）、合計を正しく保ちます。

### 5. オーバーヘッドを低く保つ（DP-LOW-OVERHEAD）

dotnet-pprofは本番で動かすためのものなので、記録が計測対象の挙動を変えてはいけません。記録のコストは計測して確認します。ホットパスを変えるときは、変更の前後で計測します。ある方式のコストがずっと大きいときは、それを受け入れず別の出どころを探します。

最適化には止めどころがあります。さらなる削減が複雑さに見合うかを先に確認します。

### 6. アプリを壊さない（DP-APP-SAFE）

プロファイラーは、アプリをクラッシュさせたり、終了コードを変えたりしてはいけません。例外を投げるのは、呼び出し側が対処できる開始時だけです。`Stop`と`Dispose`は例外を投げず、失敗をプロファイルごとに`PprofResult`とstderrで報告します。`ProcessExit`の安全網は`Environment.Exit`の後でもファイルを書き、すべてのエラーを握りつぶしてstderrに報告します。エンドポイントは、別のプロファイルの実行中は409、プロファイルできないときは503を返します。

リソースの上限（ファイルディスクリプタ、リングバッファ）は、使い切った後ではなく、使う前に確認します。

## 対象範囲と対象外

- dotnet-pprofがプロファイルするのは、自身が動くプロセスです（BenchmarkDotNetではベンチマークのプロセス）。他のプロセスへのアタッチやシステム全体のプロファイルは対象外です。
- 独自のビューアは提供しません。pprofのツールがUIです。
- カーネルレベルの分析やPMUの詳細について`perf`を置き換えるものではありません（[Relationship to `perf`](../../docs/usage.md#relationship-to-perf)を参照）。
- `heap`は、生きているオブジェクトがどこで割り当てられたかを示し、誰が保持しているかは示しません。保持グラフには`dotnet-gcdump`を使います。
