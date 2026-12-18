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

echo "== Console sample (Pprof.Start, files written on Dispose)"
console="$root/samples/ConsoleSample"
rm -rf "$console/out"
(cd "$console" && dotnet run -c "$config" --no-build)
expect "$console/out/cpu.pb.gz" 'Work\.Hash'
expect "$console/out/allocs.pb.gz" '\[alloc\] System\.String'
expect "$console/out/mutex.pb.gz" 'Work\.Contend'
go tool pprof -top "$console/out/cpu.pb.gz" | head -12

echo "== Console sample with Environment.Exit (files written on ProcessExit, exit code kept)"
rm -rf "$console/out"
set +e
(cd "$console" && dotnet run -c "$config" --no-build -- --exit)
code=$?
set -e
[ "$code" = 3 ] || fail "exit code was $code, expected 3"
for k in cpu allocs mutex; do
  go tool pprof -top "$console/out/$k.pb.gz" >/dev/null || fail "$k.pb.gz written at exit does not open"
done
echo "ok: exit code 3 and the files open"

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
expect "$work/profile.pb.gz" 'Workloads\.HashLoop|SHA256|lambda_method'
expect "$work/allocs.pb.gz" '\[alloc\] System\.String'
expect "$work/mutex.pb.gz" 'ContendOnLock'

echo "== Busy: a second profile gets 409 and go tool pprof prints the reason"
curl -fs -o /dev/null "http://127.0.0.1:$port/debug/pprof/profile?seconds=3" &
busy_pid=$!
sleep 1
busy="$(go tool pprof -top "http://127.0.0.1:$port/debug/pprof/profile?seconds=1" 2>&1 || true)"
wait "$busy_pid"
grep -q "409 Conflict - profiling is already in use" <<<"$busy" || { echo "$busy"; fail "no 409 with the reason"; }
echo "ok: 409 with the reason"

echo "All smoke checks passed on $(uname -s) $(uname -m)"
