#!/usr/bin/env bash
# End-to-end check: record profiles with the samples and open them with `go tool pprof`,
# the way a user would. Runs on Linux, macOS and Windows (Git Bash).
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
config="${CONFIGURATION:-Release}"
work="$(mktemp -d)"
trap 'kill "${app_pid:-}" 2>/dev/null || true; rm -rf "$work"' EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }

# expect <profile> <pattern>: the profile opens and a frame matching the pattern is in it.
expect() {
  local out
  out="$(go tool pprof -top -cum -nodecount=500 "$1" 2>&1)" || { echo "$out"; fail "go tool pprof could not open $1"; }
  if ! grep -Eq "$2" <<<"$out"; then
    echo "$out" | head -40
    fail "$1 has no frame matching '$2'"
  fi
  echo "ok: $1 has '$2'"
}

dotnet build "$root/DotNetPprof.slnx" -c "$config" --nologo -v q

touch "$work/started"
echo "== Console sample (Pprof.Start, files written on Dispose)"
console="$root/samples/ConsoleSample"
rm -rf "$console/out"
(cd "$console" && dotnet run -c "$config" --no-build)
expect "$console/out/cpu.pb.gz" 'Work\.Hash'
expect "$console/out/allocs.pb.gz" '\[alloc\] System\.String'
expect "$console/out/mutex.pb.gz" 'Work\.Contend'
go tool pprof -top "$console/out/cpu.pb.gz" | head -12
# Source lines: -list shows Work.Hash in Program.cs with time on its lines.
go tool pprof -list 'Work\.Hash' "$console/out/cpu.pb.gz" | grep -E 'Work\.Hash.* in .*Program\.cs' >/dev/null \
  || { go tool pprof -list 'Work\.Hash' "$console/out/cpu.pb.gz" | head -20; fail "no source lines for Work.Hash"; }
# Frames without a line stay in the same function: no second Work.Hash "in <module>" without a file.
if go tool pprof -list 'Work\.Hash' "$console/out/cpu.pb.gz" 2>&1 | grep -q 'could not find file'; then
  go tool pprof -list 'Work\.Hash' "$console/out/cpu.pb.gz" 2>&1 | head -20; fail "Work.Hash is split: some frames have no source file"
fi
echo "ok: -list shows Work.Hash with source lines"

# Names without parameter lists, like Go: "Work.Hash", not "Work.Hash(int32)".
go tool pprof -top "$console/out/cpu.pb.gz" | grep -E ' Work\.Hash$' >/dev/null \
  || { go tool pprof -top "$console/out/cpu.pb.gz" | head -20; fail "Work.Hash has a parameter list in its name"; }
echo "ok: function names have no parameter list"

# Instructions of JIT code: its code is saved (CodeDirectory) where the OS sampler runs (Linux).
# Where perf_event_open is refused (perf_event_paranoid above 2, as on the arm64 runners before the
# sysctl below), the profile comes from the SampleProfiler, which has no instruction addresses.
if [ "$(uname -s)" = Linux ] && go tool pprof -comments "$console/out/cpu.pb.gz" | grep -q "cpu from the .NET runtime's SampleProfiler"; then
  echo "skip: -disasm of JIT code needs the OS sampler (perf_event_paranoid is $(cat /proc/sys/kernel/perf_event_paranoid))"
elif [ "$(uname -s)" = Linux ]; then
  go tool pprof -disasm 'Work\.Hash' "$console/out/cpu.pb.gz" 2>&1 | grep -Eq '^ +[^ ]+ +[^ ]+ +[0-9a-f]{8,}: ' \
    || { go tool pprof -disasm 'Work\.Hash' "$console/out/cpu.pb.gz" 2>&1 | head -20; fail "-disasm shows no instructions of the JIT code of Work.Hash"; }
  echo "ok: -disasm shows the JIT code of Work.Hash"
fi

# The macOS sampler needs no rights and is the default there.
if [ "$(uname -s)" = Darwin ]; then
  go tool pprof -comments "$console/out/cpu.pb.gz" | grep -q "sampled by the OS (macOS)" ||
    { go tool pprof -comments "$console/out/cpu.pb.gz"; fail "the cpu profile is not from the macOS sampler"; }
  expect "$console/out/cpu.pb.gz" '\[libcorecrypto\.dylib\]'
  echo "ok: the macOS sampler, with native frames under Work.Hash"
fi
# The Windows sampler needs no rights, but it runs only where it is asked for (CpuSampler.Os).
os_sampler() { go tool pprof -comments "$1" | grep -q "sampled by the OS (Windows)" || { go tool pprof -comments "$1"; fail "$1 is not from the Windows sampler"; }; }
windows=""
case "$(uname -s)-$(uname -m)" in MINGW*-x86_64 | MSYS*-x86_64) windows=1 ;; esac
own_sampler=""
if [ -n "$windows" ]; then own_sampler=Windows; elif [ "$(uname -s)" = Darwin ]; then own_sampler=macOS; fi
if [ -n "$windows" ]; then
  # Into a variable first: grep -q ends at its match, and the pipe would fail with it (pipefail).
  said="$(go tool pprof -comments "$console/out/cpu.pb.gz")"
  case "$said" in *"is what the .NET runtime's SampleProfiler sampled"*) ;; *) echo "$said"; fail "without CpuSampler.Os the cpu profile is not from the runtime's sampler" ;; esac
  case "$said" in *"cpu from the .NET runtime's SampleProfiler, because"*) echo "$said"; fail "the runtime's sampler is called a fallback on Windows" ;; esac
  echo "ok: on Windows the runtime's sampler is the default, and no fallback"
  rm -rf "$console/out"
  (cd "$console" && dotnet run -c "$config" --no-build -- --os-sampler)
  os_sampler "$console/out/cpu.pb.gz"
  expect "$console/out/cpu.pb.gz" 'Work\.Hash'
  expect "$console/out/cpu.pb.gz" '\[bcryptPrimitives\.dll\]'
  echo "ok: the Windows sampler with CpuSampler.Os, with native frames under Work.Hash"
fi

for exit in --exit --exit-while-stopping; do
  echo "== Console sample with Environment.Exit, $exit (files written on ProcessExit, exit code kept)"
  rm -rf "$console/out"
  set +e
  (cd "$console" && dotnet run -c "$config" --no-build -- "$exit")
  code=$?
  set -e
  [ "$code" = 3 ] || fail "exit code was $code, expected 3"
  for k in cpu allocs mutex; do
    go tool pprof -top "$console/out/$k.pb.gz" >/dev/null || fail "$k.pb.gz written at exit does not open"
  done
  echo "ok: exit code 3 and the files open"
done

ended="$root/samples/ExitCheck"
# opens <what>: the three profiles of the exit check open.
opens() {
  for k in cpu allocs mutex; do
    go tool pprof -top "$ended/out/$k.pb.gz" >/dev/null || { cat "$work/signal.log" "$work/ctrl-c.cast" 2>/dev/null | tail -n 30; fail "$k.pb.gz after $1 does not open"; }
  done
}
if [ "$(uname -s)" = Linux ] || [ "$(uname -s)" = Darwin ]; then
  # signalled <signal> <way>: runs the exit check in the background, sends the signal once it is ready; sets $code.
  # Its own process group (set -m): a background job of a script ignores SIGINT otherwise.
  # A process that does not end is killed after 30 s: exit code 137.
  signalled() {
    rm -rf "$ended/out" "$work/signal.log" "$work/signal.err"
    if [ "$2" = blocked-stderr ]; then mkfifo "$work/signal.err"; exec 9<>"$work/signal.err"; fi
    set -m
    (cd "$ended" && exec dotnet "bin/$config/net10.0/ExitCheck.dll" "$2" >"$work/signal.log" 2>"$work/signal.err") &
    app_pid=$!
    set +m
    for _ in $(seq 1 60); do grep -q ready "$work/signal.log" 2>/dev/null && break; sleep 0.5; done
    if [ "$2" = blocked-stderr ]; then sleep 1; fi # the pipe fills up
    kill "-$1" "$app_pid"
    for _ in $(seq 1 60); do kill -0 "$app_pid" 2>/dev/null || break; sleep 0.5; done
    kill -KILL "$app_pid" 2>/dev/null || true
    set +e
    wait "$app_pid"
    code=$?
    set -e
    app_pid=""
    if [ "$2" = blocked-stderr ]; then exec 9>&-; rm "$work/signal.err"; else cat "$work/signal.err" >>"$work/signal.log"; fi
  }
  # ends <code>: the last run ended with this exit code.
  ends() { [ "$code" = "$1" ] || { cat "$work/signal.log"; fail "exit code was $code, expected $1"; }; }
  for signal in INT:130 TERM:143; do
    echo "== Ended by SIG${signal%%:*} (files written, ended by the signal as without the profiler)"
    signalled "${signal%%:*}" plain
    ends "${signal##*:}"
    opens "SIG${signal%%:*}"
    if go tool pprof -comments "$ended/out/allocs.pb.gz" | grep -q 'without rundown'; then fail "the recording was not stopped before the exit"; fi
    echo "ok: the files open and the exit code is $code"
  done
  echo "== The app handles SIGTERM itself, handler registered after Pprof.Start (the recording goes on to its end)"
  signalled TERM handled-after
  ends 0
  opens handled-after
  if grep -q 'the recording ends here' "$work/signal.log"; then cat "$work/signal.log"; fail "the profiler did not leave the signal to the app"; fi
  expect "$ended/out/cpu.pb.gz" 'Work\.AfterSignal'
  # .NET calls that handler after the profiler's, which cannot know that the signal will be cancelled.
  echo "== The app handles SIGTERM itself, handler registered before Pprof.Start (the files first, then its shutdown)"
  signalled TERM handled-before
  ends 0
  opens handled-before
  grep -q 'the recording ends here' "$work/signal.log" || { cat "$work/signal.log"; fail "nothing says that the recording ended at the signal"; }
  grep -q 'stopped by the app' "$work/signal.log" || { cat "$work/signal.log"; fail "the app did not shut down by itself"; }
  echo "ok: the app shut down by itself and the files open"
  echo "== The app sees SIGINT, does not cancel it and returns from Main while the files are written"
  signalled INT not-cancelled
  ends 130
  opens not-cancelled
  echo "ok: still ended by the signal"
  echo "== A blocked stderr and a blocked thread pool do not keep the process from ending"
  signalled TERM blocked-stderr
  ends 143
  signalled TERM blocked-pool
  ends 143
  opens "SIGTERM with a blocked thread pool"
  echo "ok: ended by the signal"
fi

# exits <way>: runs the exit check, which ends itself with exit code 9. Killed after 30 s: a hang must not stop the script.
exits() {
  rm -rf "$ended/out"
  (cd "$ended" && exec dotnet "bin/$config/net10.0/ExitCheck.dll" "$1" >"$work/signal.log" 2>&1) &
  app_pid=$!
  for _ in $(seq 1 60); do kill -0 "$app_pid" 2>/dev/null || break; sleep 0.5; done
  kill -KILL "$app_pid" 2>/dev/null || true
  set +e
  wait "$app_pid"
  code=$?
  set -e
  app_pid=""
  [ "$code" = 9 ] || { cat "$work/signal.log"; fail "$1: exit code was $code, expected 9"; }
}
echo "== A blocked thread pool: Environment.Exit and Stop write the files and end, and so does a new recording"
for way in exit-blocked-pool dispose-blocked-pool; do
  exits "$way"
  opens "$way"
  # The exit waits for the messages: both profiles that end without a rundown are reported, to the end of the line.
  if [ "$way" = exit-blocked-pool ]; then
    for k in allocs mutex; do
      grep -q "the $k profile .* is degraded: .*some methods unnamed" "$work/signal.log" || { cat "$work/signal.log"; fail "$way: the $k profile is not reported"; }
    done
  fi
done
echo "== A blocked stderr: Stop returns, also in a ProcessExit handler of the app"
for way in dispose-blocked-stderr exit-blocked-stderr; do
  exits "$way"
  go tool pprof -top "$ended/out/allocs.pb.gz" >/dev/null || fail "allocs.pb.gz after $way does not open"
done
echo "== Environment.Exit on another thread, while Main disposes the profile and returns"
exits exit-main-returns
opens "Environment.Exit while Main returns"
echo "ok: the files open and the exit code is $code"

echo "== Ctrl+C typed in a terminal (on Windows a console event, which kill cannot send)"
# scenetake runs the exit check in a pseudo-terminal (ConPTY on Windows), waits for its output and presses the key.
dotnet tool install scenetake --version 1.5.1 --tool-path "$work/tools" >/dev/null
case "$(uname -s)" in
  Linux | Darwin) terminal_shell=bash; terminal_dir="$ended" ;;
  *) terminal_shell=pwsh; terminal_dir="$(cygpath -m "$ended")" ;;
esac
# ctrl_c <way> <text> [keys]: presses Ctrl+C once the check is ready, then the other keys, and waits for the text.
ctrl_c() {
  rm -rf "$ended/out"
  cat >"$work/ctrl-c.yaml" <<EOF
width: 200
shell: $terminal_shell
cwd: "$terminal_dir"
settings: { typing-speed: 0, pre-delay: 0, post-delay: 0 }
steps:
  - run: dotnet bin/$config/net10.0/ExitCheck.dll $1
    pty: true
    timeout: 60
    keys:
      - wait: "ready"
      - key: ctrl+c
${3:-}
      - wait: "$2"
EOF
  (cd "$work" && tools/scenetake ctrl-c.yaml) >"$work/ctrl-c.log" 2>&1 </dev/null || { cat "$work/ctrl-c.log"; fail "scenetake failed"; }
  grep -Fq "$2" "$work/ctrl-c.cast" \
    || { cat "$work/ctrl-c.log"; tail -n 20 "$work/ctrl-c.cast"; fail "Ctrl+C ($1): no '$2' in the terminal"; }
  if grep -q 'stopped after' "$work/ctrl-c.log"; then cat "$work/ctrl-c.log"; fail "Ctrl+C ($1): the process did not end"; fi
}
ctrl_c plain "mutex.pb.gz"
opens "Ctrl+C"
echo "ok: Ctrl+C writes the files"
ctrl_c handled-after "stopped by the app"
opens "Ctrl+C (handled-after)"
expect "$ended/out/cpu.pb.gz" 'Work\.AfterSignal'
if [ "$terminal_shell" = pwsh ]; then
  # Windows holds the second Ctrl+C back until the handler of the first returned: the files are written.
  ctrl_c plain "mutex.pb.gz" "      - { sleep: 0, key: ctrl+c }"
  opens "a second Ctrl+C"
  echo "ok: a second Ctrl+C on Windows does not lose the files"
fi

if [ "$(uname -s)" = Linux ]; then
  # The runs above ended by Dispose, Environment.Exit and signals: none leaves its temporary files.
  left="$(find "${TMPDIR:-/tmp}" /tmp -maxdepth 1 \( -name 'jit-*.dump' -o -name 'dotnet-pprof-*.nettrace*' \) -newer "$work/started" 2>/dev/null || true)"
  [ -z "$left" ] || fail "temporary files left: $left"
  echo "ok: no temporary files left"
fi

echo "== Heap profile: a leak shows as live bytes, its fix does not"
# inuse_mb <profile>: the live bytes of a heap profile, in MB (integer).
# An empty profile (nothing left alive) prints "Total samples = 0" without a unit.
inuse_mb() { go tool pprof -top -unit=MB "$1" 2>/dev/null | sed -nE 's/.*Total samples = ([0-9.]+)(MB)?( .*)?$/\1/p' | cut -d. -f1; }
tuning="$root/samples/TuningConsole"
rm -rf "$tuning/out"
(cd "$tuning" && dotnet run -c "$config" --no-build -- leak v0 && dotnet run -c "$config" --no-build -- leak v1)
expect "$tuning/out/leak-v0.heap.pb.gz" 'JobRunner\.Run'
leak="$(inuse_mb "$tuning/out/leak-v0.heap.pb.gz")"
fixed="$(inuse_mb "$tuning/out/leak-v1.heap.pb.gz")"
[ "${leak:-0}" -ge 200 ] || fail "leak: ${leak:-?} MB in use, expected about 300"
[ "${fixed:-999}" -le 20 ] || fail "fixed: ${fixed:-?} MB in use, expected almost nothing"
echo "ok: leak ${leak} MB in use, fixed ${fixed} MB"

echo "== NativeAOT sample (Pprof.Start: the CPU profile comes from perf_event, Linux only)"
if [ "$(uname -s)" = Linux ]; then
  paranoid="$(cat /proc/sys/kernel/perf_event_paranoid)"
  if [ "$paranoid" -gt 1 ] && [ -n "${CI:-}" ]; then
    # Hosted runners restrict perf events. 2 allows the cpu profile; the block profile samples context
    # switches in the kernel and needs 1.
    sudo sysctl -q kernel.perf_event_paranoid=1
    paranoid=1
  fi
  # The block profile needs paranoid 1 or lower, or root (CAP_PERFMON).
  block_args=""
  if [ "$paranoid" -le 1 ] || [ "$(id -u)" = 0 ]; then block_args="--block"; fi
  if [ "$paranoid" -gt 2 ]; then
    echo "skip: kernel.perf_event_paranoid is $paranoid (needs 2 or lower)"
  else
    case "$(uname -m)" in x86_64) rid=linux-x64 ;; aarch64) rid=linux-arm64 ;; *) rid="" ;; esac
    aot="$work/aot"
    dotnet publish "$root/samples/NativeAotSample" -c "$config" -r "$rid" -o "$aot" --nologo -v q
    set +e
    (cd "$work" && "$aot/NativeAotSample" --exit $block_args)
    code=$?
    set -e
    [ "$code" = 3 ] || fail "NativeAOT sample exit code was $code, expected 3"
    native="$work/out/cpu.pb.gz"
    # C#-like names from the .dbg file, the C# caller of a native library, and the code in memfd.
    expect "$native" 'NativeAotSample\.Work\.IsPrime$'
    expect "$native" 'System\.Security\.Cryptography\.SHA256\.HashData$'
    if [ -n "$rid" ]; then
      expect "$native" ' jit_block_hot$'
      expect "$native" '\[memfd:sample-jit\]$'
      # The generated code is called from C#: its caller is on the stack (frame pointers in the block).
      go tool pprof -peek 'jit_block_hot' "$native" | grep -q 'GeneratedCode.Run' \
        || { go tool pprof -peek 'jit_block_hot' "$native"; fail "jit_block_hot has no C# caller"; }
      echo "ok: jit_block_hot is called from GeneratedCode.Run"
      # Its instructions, from the code saved for -disasm (x64: dec rdi; jne; arm64: subs x0, x0, #1; b.ne).
      # The time is on the loop: on the decrement or, by skid, on the branch after it.
      go tool pprof -disasm 'jit_block_hot' "$native" 2>&1 | grep -Eiq '[0-9.]+m?s +[0-9a-f]+: +(DECQ|JNE|SUBS|BNE)' \
        || { go tool pprof -disasm 'jit_block_hot' "$native" 2>&1 | head -20; fail "-disasm shows no instructions of jit_block_hot"; }
      echo "ok: -disasm shows the samples on the loop of jit_block_hot"
    fi
    # Source lines of AOT code, from the DWARF line table in the .dbg file: time on IsPrime's loop.
    loop="$(grep -n 'd \* d <= n' "$root/samples/NativeAotSample/Program.cs" | cut -d: -f1)"
    go tool pprof -list 'Work\.IsPrime' "$native" | grep -E "^ +[^ ]+ +[0-9.]+m?s +($loop|$((loop + 1))):" >/dev/null \
      || { go tool pprof -list 'Work\.IsPrime' "$native" | head -20; fail "NativeAOT: no source lines for Work.IsPrime"; }
    echo "ok: NativeAOT code has source lines"
    # TraceEvent's Windows-only native files (ETW, PDB reading) stay out of the output.
    if ls "$aot" | grep -Eiq 'msdia140|KernelTraceControl|TraceReloggerLib|Dia2Lib'; then
      ls -R "$aot"; fail "the AOT output has TraceEvent's Windows native files"
    fi
    echo "ok: no Windows native files in the AOT output"
    # Wall clock under NativeAOT: the SampleProfiler read without TraceEvent, names from ELF symbols.
    expect "$work/out/wall.pb.gz" 'NativeAotSample\.Work\.Wait$'
    go tool pprof -top "$work/out/wall.pb.gz" | grep -q 'Type: wall' || fail "wall.pb.gz is not a wall profile"
    # Every sampler stops before any profile is converted: the conversion is in no profile, and the wall profile
    # covers the same time as the cpu profile.
    if go tool pprof -top -cum -nodecount=1000 "$work/out/wall.pb.gz" 2>/dev/null | grep -Eq 'NativeProfileConverter|DwarfLines'; then
      fail "aot wall: the conversion of the profiles is in the wall profile"
    fi
    dur_ms() { go tool pprof -top "$1" 2>/dev/null | sed -nE 's/^Duration: ([0-9.]+)(m?s),.*/\1 \2/p' | awk '{ print ($2 == "s") ? $1 * 1000 : $1 }'; }
    cpu_dur=$(dur_ms "$native"); wall_dur=$(dur_ms "$work/out/wall.pb.gz")
    awk -v c="$cpu_dur" -v w="$wall_dur" 'BEGIN { d = w - c; if (d < 0) d = -d; exit !(c > 0 && d <= 50) }' \
      || fail "aot wall: Duration ${wall_dur} ms, cpu ${cpu_dur} ms: they should cover the same time"
    echo "ok: aot wall and cpu cover the same time (${wall_dur} ms, ${cpu_dur} ms)"
    if [ -n "$block_args" ]; then
      # Off-CPU time: the contending threads wait in the lock.
      expect "$work/out/block.pb.gz" 'System\.Threading\.Lock\.Enter'
      expect "$work/out/block.pb.gz" 'NativeAotSample\.Work\.Contend'
    else
      echo "skip block: kernel.perf_event_paranoid is $paranoid (needs 1 or lower)"
    fi
    # The values, against a workload with a known split (samples/ProfileCheck): each thread reports its user
    # CPU time from the kernel and its elapsed time; the profiles must agree within 15 %.
    dotnet publish "$root/samples/ProfileCheck" -c "$config" -r "$rid" -o "$work/check" --nologo -v q
    "$work/check/ProfileCheck" "$work/check-out" $([ -n "$block_args" ] || echo --no-block) >/dev/null
    cum_ms() { go tool pprof -top -cum -nodecount=400 -unit=ms "$1" 2>/dev/null | grep -E "Check(\.|::)$2(\[[^]]*\])?$" | awk '{sub(/ms$/, "", $4); print $4}' | head -1; }
    ref_ms() { sed -nE "s/^$1 .*$2=([0-9]+).*/\1/p" "$work/check-out/expected.txt"; }
    near() { # near <what> <measured> <reference>
      awk -v m="${2:-0}" -v r="$3" 'BEGIN { exit !(r > 0 && m >= r * 0.85 && m <= r * 1.15) }' \
        || { cat "$work/check-out/expected.txt"; fail "$1: profile says ${2:-nothing} ms, the kernel/clock says $3 ms"; }
      echo "ok: $1 $2 ms (reference $3 ms)"
    }
    near "cpu Spin1000" "$(cum_ms "$work/check-out/cpu.pb.gz" Spin1000)" "$(ref_ms spin1000 user_ms)"
    near "cpu HoldLock" "$(cum_ms "$work/check-out/cpu.pb.gz" HoldLock)" "$(ref_ms holder user_ms)"
    if [ -n "$block_args" ]; then
      # Where the kernel may be sampled (as for block), the time in system calls counts: user + system.
      near "cpu Syscalls (user + kernel)" "$(cum_ms "$work/check-out/cpu.pb.gz" Syscalls)" "$(ref_ms syscalls cpu_ms)"
    fi
    near "wall Sleep1000" "$(cum_ms "$work/check-out/wall.pb.gz" Sleep1000)" "$(ref_ms sleep1000 elapsed_ms)"
    near "wall WaitLock" "$(cum_ms "$work/check-out/wall.pb.gz" WaitLock)" "$(ref_ms waiter elapsed_ms)"
    if [ -n "$block_args" ]; then
      near "block Sleep1000" "$(cum_ms "$work/check-out/block.pb.gz" Sleep1000)" "$(ref_ms sleep1000 elapsed_ms)"
      near "block WaitLock" "$(cum_ms "$work/check-out/block.pb.gz" WaitLock)" "$(ref_ms waiter elapsed_ms)"
    fi
    # The same workload under JIT: the cpu profile is the OS sampler there too (CpuSampler.Auto), with the
    # jitdump for names and the callers that the frame-pointer walk skips (OSR, frameless methods) put back.
    dotnet build "$root/samples/ProfileCheck" -c "$config" -p:PublishAot=false -o "$work/check-jit" --nologo -v q
    dotnet "$work/check-jit/ProfileCheck.dll" "$work/check-jit-out" $([ -n "$block_args" ] || echo --no-block) >/dev/null
    cp "$work/check-jit-out/expected.txt" "$work/check-out/expected.txt"
    go tool pprof -comments "$work/check-jit-out/cpu.pb.gz"
    near "jit cpu Spin1000" "$(cum_ms "$work/check-jit-out/cpu.pb.gz" Spin1000)" "$(ref_ms spin1000 user_ms)"
    near "jit cpu HoldLock" "$(cum_ms "$work/check-jit-out/cpu.pb.gz" HoldLock)" "$(ref_ms holder user_ms)"
    if [ -n "$block_args" ]; then
      # Where the kernel may be sampled (as for block), the time in system calls counts: user + system.
      near "jit cpu Syscalls (user + kernel)" "$(cum_ms "$work/check-jit-out/cpu.pb.gz" Syscalls)" "$(ref_ms syscalls cpu_ms)"
    fi
    go tool pprof -comments "$work/check-jit-out/cpu.pb.gz" | grep -q "sampled by the OS" \
      || fail "jit cpu: not from the OS sampler: $(go tool pprof -comments "$work/check-jit-out/cpu.pb.gz")"
    near "jit wall Sleep1000" "$(cum_ms "$work/check-jit-out/wall.pb.gz" Sleep1000)" "$(ref_ms sleep1000 elapsed_ms)"
    near "jit wall WaitLock" "$(cum_ms "$work/check-jit-out/wall.pb.gz" WaitLock)" "$(ref_ms waiter elapsed_ms)"
    if [ -n "$block_args" ]; then
      # With context switches allowed, the wall profile comes from the OS (no thread suspension by the runtime).
      go tool pprof -comments "$work/check-jit-out/wall.pb.gz" | grep -q "wall clock from the OS" \
        || fail "jit wall: not from the OS: $(go tool pprof -comments "$work/check-jit-out/wall.pb.gz")"
      go tool pprof -comments "$work/check-out/wall.pb.gz" | grep -q "wall clock from the OS" \
        || fail "aot wall: not from the OS: $(go tool pprof -comments "$work/check-out/wall.pb.gz")"
      echo "ok: the wall profiles come from the OS"
    fi
    if [ -n "$block_args" ]; then
      near "jit block Sleep1000" "$(cum_ms "$work/check-jit-out/block.pb.gz" Sleep1000)" "$(ref_ms sleep1000 elapsed_ms)"
      near "jit block WaitLock" "$(cum_ms "$work/check-jit-out/block.pb.gz" WaitLock)" "$(ref_ms waiter elapsed_ms)"
    fi
    # Where perf_event_open is refused (a container's default seccomp profile), the JIT cpu profile falls back
    # to the runtime's sampler and says it is approximate.
    if command -v cc >/dev/null; then
      cc -o "$work/noperf_exec" "$root/scripts/noperf_exec.c"
      "$work/noperf_exec" dotnet "$work/check-jit/ProfileCheck.dll" "$work/check-noperf" --cpu-only --no-block >/dev/null
      go tool pprof -comments "$work/check-noperf/cpu.pb.gz" | grep -q "cpu from the .NET runtime's SampleProfiler, because" \
        || fail "jit cpu without perf_event: no fallback note: $(go tool pprof -comments "$work/check-noperf/cpu.pb.gz")"
      go tool pprof -comments "$work/check-noperf/cpu.pb.gz" | grep -q "The share of a function is APPROXIMATE" \
        || fail "jit cpu without perf_event: nothing says what the runtime's sampler cannot place"
      echo "ok: without perf_event the jit cpu profile falls back and says so"
      # Its amounts are the CPU time that the OS counted for each thread, as with the OS sampler.
      cp "$work/check-noperf/expected.txt" "$work/check-out/expected.txt"
      near "jit cpu without perf_event Spin1000" "$(cum_ms "$work/check-noperf/cpu.pb.gz" Spin1000)" "$(ref_ms spin1000 user_ms)"
      near "jit cpu without perf_event HoldLock" "$(cum_ms "$work/check-noperf/cpu.pb.gz" HoldLock)" "$(ref_ms holder user_ms)"
      asleep="$(cum_ms "$work/check-noperf/cpu.pb.gz" Sleep1000 || true)"
      awk -v v="${asleep:-0}" 'BEGIN { exit !(v < 20) }' || fail "jit cpu without perf_event: a sleeping thread has $asleep ms of CPU time"
      # The wall profile falls back to the runtime's SampleProfiler, with the same values.
      "$work/noperf_exec" dotnet "$work/check-jit/ProfileCheck.dll" "$work/check-noperf-wall" --no-block >/dev/null
      cp "$work/check-noperf-wall/expected.txt" "$work/check-out/expected.txt"
      near "jit wall without perf_event Sleep1000" "$(cum_ms "$work/check-noperf-wall/wall.pb.gz" Sleep1000)" "$(ref_ms sleep1000 elapsed_ms)"
      if go tool pprof -comments "$work/check-noperf-wall/wall.pb.gz" | grep -q "wall clock from the OS"; then fail "jit wall without perf_event: still from the OS"; fi
    fi
    # An app published ReadyToRun: its precompiled methods get their lines from the image's debug info.
    dotnet publish "$root/samples/ConsoleSample" -c "$config" -r "$rid" --self-contained false -p:PublishReadyToRun=true -o "$work/r2r" --nologo -v q
    (cd "$work/r2r" && ./ConsoleSample >/dev/null)
    # Work.Hash spends its time in SHA256.HashData: nearly all of it is on that call's line. The other lines of
    # the loop get a few samples or none, so no check depends on them.
    call="$(grep -n 'SHA256\.HashData(data);' "$root/samples/ConsoleSample/Program.cs" | cut -d: -f1)"
    go tool pprof -list 'Work\.Hash' -unit=ms "$work/r2r/out/cpu.pb.gz" | awk -v line="$call:" '
        $3 == "(flat," { total += $2 }
        $3 == line     { on += $2 }
        END { exit !(total > 0 && on >= total * 0.9) }' \
      || { go tool pprof -list 'Work\.Hash' "$work/r2r/out/cpu.pb.gz" | head -20; fail "ReadyToRun: less than 90 % of Work.Hash is on its HashData call (line $call)"; }
    echo "ok: ReadyToRun code has source lines"
    # Threads started after the profile are sampled too.
    go tool pprof -tags "$native" | grep -q ': worker$' || { go tool pprof -tags "$native"; fail "no samples of the worker threads"; }
    echo "ok: worker threads are sampled"
    # Instruction level: every location keeps its address.
    go tool pprof -top -addresses "$native" | grep -Eq '^ +[0-9.]+m?s .* [0-9a-f]{8,} NativeAotSample\.Work\.IsPrime ' \
      || { go tool pprof -top -addresses "$native" | head -20; fail "no addresses for NativeAotSample.Work.IsPrime"; }
    echo "ok: -addresses shows NativeAotSample.Work.IsPrime per instruction"
  fi
else
  echo "skip: not Linux"
fi

echo "== Web sample (go tool pprof <URL>)"
port=5199
ASPNETCORE_URLS="http://127.0.0.1:$port" dotnet run -c "$config" --no-build --no-launch-profile \
  --project "$root/samples/SampleApp" >"$work/app.log" 2>&1 &
app_pid=$!
for _ in $(seq 1 60); do
  curl -fs "http://127.0.0.1:$port/cpu" >/dev/null 2>&1 && break
  sleep 1
done
curl -fs "http://127.0.0.1:$port/cpu" >/dev/null || { cat "$work/app.log"; fail "the web sample did not start"; }

load() { local end=$((SECONDS + $2)); while [ $SECONDS -lt $end ]; do curl -fs "http://127.0.0.1:$port/$1" >/dev/null; done; }
# fetch <endpoint> <workload>: record 3 seconds while the workload runs, as `go tool pprof <URL>` does.
fetch() {
  load "$2" 4 &
  local load_pid=$!
  go tool pprof -proto "http://127.0.0.1:$port/debug/pprof/$1?seconds=3" >"$work/$1.pb.gz"
  wait "$load_pid"
}
fetch profile cpu
fetch allocs alloc
fetch mutex lock
fetch heap alloc
if [ "$(uname -s)" = Linux ]; then
  # pprof takes the first mapping as the main binary, also when its own code has no sample.
  go tool pprof -top "$work/profile.pb.gz" 2>/dev/null | grep -Eq '^File: (SampleApp|dotnet|\[dotnet\])$' \
    || { go tool pprof -top "$work/profile.pb.gz" 2>/dev/null | head -3; fail "profile.pb.gz is not named after the app"; }
  echo "ok: profile.pb.gz is named after the app"
fi
expect "$work/profile.pb.gz" 'Workloads\.HashLoop|SHA256|lambda_method'
expect "$work/allocs.pb.gz" '\[alloc\] System\.String'
expect "$work/mutex.pb.gz" 'ContendOnLock'
go tool pprof -top "$work/heap.pb.gz" | grep -q 'Type: inuse_space' || fail "heap.pb.gz is not an inuse_space profile"
echo "ok: $work/heap.pb.gz is an inuse_space profile"

echo "== Busy: a second profile gets 409 and go tool pprof prints the reason"
curl -fs -o /dev/null "http://127.0.0.1:$port/debug/pprof/profile?seconds=3" &
busy_pid=$!
sleep 1
busy="$(go tool pprof -top "http://127.0.0.1:$port/debug/pprof/profile?seconds=1" 2>&1 || true)"
wait "$busy_pid"
grep -q "409 Conflict - profiling is already in use" <<<"$busy" || { echo "$busy"; fail "no 409 with the reason"; }
echo "ok: 409 with the reason"

echo "== The profile's quality in a response header"
quality="$(curl -fs -D - -o /dev/null "http://127.0.0.1:$port/debug/pprof/profile?seconds=1" | tr -d '\r' | grep -i '^X-Dotnet-Pprof-Quality:' || true)"
grep -Eqi '^X-Dotnet-Pprof-Quality: (ok|degraded)(; .*)?; source=(os|runtime)' <<<"$quality" || fail "no X-Dotnet-Pprof-Quality header: '$quality'"
echo "ok: $quality"

# (Dia2Lib and TraceReloggerLib are also lib/ assemblies of TraceEvent, so a JIT build keeps them; NativeAOT drops them.)
echo "== NuGet package: TraceEvent's Windows native files are left out, the app's own file of the same name stays"
# The package, not a project reference: its buildTransitive targets run as in a user's project.
pkg="$work/pkg"
dotnet pack "$root/src/DotNetPprof/DotNetPprof.csproj" -c "$config" -p:Version=0.0.0-smoke -o "$pkg/feed" --nologo -v q
mkdir -p "$pkg/app"
cat > "$pkg/app/App.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <RestorePackagesPath>$(MSBuildThisFileDirectory)packages</RestorePackagesPath>
    <RestoreAdditionalProjectSources>$(MSBuildThisFileDirectory)../feed</RestoreAdditionalProjectSources>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="DotNetPprof" Version="0.0.0-smoke" />
    <None Update="msdia140.dll" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
XML
echo 'System.Console.WriteLine();' > "$pkg/app/Program.cs"
echo 'the app'"'"'s own file' > "$pkg/app/msdia140.dll"
dotnet build "$pkg/app/App.csproj" -c "$config" -o "$pkg/out" --nologo -v q
[ -f "$pkg/out/msdia140.dll" ] || fail "the app's own msdia140.dll is missing from its output"
if (cd "$pkg/out" && find . \( -iname 'msdia140.dll' -o -iname 'KernelTraceControl*.dll' \) ! -path './msdia140.dll') | grep -q .; then
  ls -R "$pkg/out"; fail "the output has TraceEvent's Windows native files"
fi
[ -f "$pkg/out/runtimes/win-x64/native/dotnet_pprof_sampler.dll" ] || { ls -R "$pkg/out"; fail "the package does not bring the native part of the Windows sampler"; }
for rid in osx-arm64 osx-x64; do
  [ -f "$pkg/out/runtimes/$rid/native/libdotnet_pprof_sampler.dylib" ] || { ls -R "$pkg/out"; fail "the package does not bring the native part of the macOS sampler ($rid)"; }
done
echo "ok: the app's own msdia140.dll is kept, TraceEvent's files are not copied"
dotnet build "$pkg/app/App.csproj" -c "$config" -o "$pkg/keep" -p:DotNetPprofKeepTraceEventNative=true --nologo -v q
[ -f "$pkg/keep/amd64/msdia140.dll" ] || fail "DotNetPprofKeepTraceEventNative=true does not keep TraceEvent's files"
echo "ok: DotNetPprofKeepTraceEventNative=true keeps them"

# The cpu profile of the runtime's sampler, with the CPU time the OS counted per thread: a profile that says Ok has
# each function at its own CPU time, on every OS (one that says Degraded is not held to it).
CHECK=1 "$root/scripts/sampler-check.sh" runtime ordinary,idle || fail "a cpu profile of the runtime's sampler says Ok and is off"
echo "ok: an Ok cpu profile of the runtime's sampler has each function at its CPU time"

if [ -n "$own_sampler" ]; then
  # The Windows and the macOS sampler, also with functions under a millisecond and with more busy threads than cores. (Not
  # "interleaved": what its small functions cost is measured alone, and in turn they cost more.)
  # Nor "leaves" on macOS: it is compared with the cost of a call before the recording, and a runner's virtual cores
  # change their speed by more than the check allows.
  scenarios=ordinary,parallel,bursts,busy,blocking,pinvoke,oversubscribed,idle
  [ "$own_sampler" = macOS ] || scenarios="$scenarios,leaves"
  CHECK=1 "$root/scripts/sampler-check.sh" os "$scenarios" || fail "a cpu profile of the $own_sampler sampler says Ok and is off"
  echo "ok: a cpu profile of the $own_sampler sampler has each function at its CPU time"
fi

echo "All smoke checks passed on $(uname -s) $(uname -m)"
