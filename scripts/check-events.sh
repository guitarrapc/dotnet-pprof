#!/usr/bin/env bash
# The event profile (PprofOptions.Event) against the kernel's own counts, under JIT and NativeAOT.
# samples/ProfileCheck --event runs threads that cause the event (a random walk through 256 MB, a spin loop, page
# faults); each counts the event for itself with a counting perf event. The profile's value per thread must match
# within 5% (or 3 periods, for small counts). Its default periods follow kernel.perf_event_max_sample_rate.
#
# Hardware events need a machine with a PMU the kernel exposes (bare metal, or a VM with PMU passthrough):
#   ls /sys/bus/event_source/devices    -> cpu (or cpu_core + cpu_atom, armv8_*)
# Needs the .NET 10 SDK (+ NativeAOT prerequisites: clang, zlib1g-dev) and Go (go tool pprof).
#
#   scripts/check-events.sh [event ...]     default: cycles instructions cache-misses dTLB-load-misses branch-misses minor-faults
# (LLC-load-misses and others exist on some CPUs only: AMD Zen 4 has no LLC-load-misses.)
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
events=("$@")
[ ${#events[@]} -gt 0 ] || events=(cycles instructions cache-misses dTLB-load-misses branch-misses minor-faults)

echo "kernel $(uname -r), $(uname -m), perf_event_paranoid $(cat /proc/sys/kernel/perf_event_paranoid)"
echo "PMUs: $(ls /sys/bus/event_source/devices | tr '\n' ' ')"
grep -m1 'model name' /proc/cpuinfo || true

case "$(uname -m)" in x86_64) rid=linux-x64 ;; aarch64) rid=linux-arm64 ;; *) echo "unsupported machine $(uname -m)"; exit 1 ;; esac
dotnet publish "$root/samples/ProfileCheck" -c Release -r "$rid" -o "$work/aot" --nologo -v q
dotnet build "$root/samples/ProfileCheck" -c Release -p:PublishAot=false -o "$work/jit" --nologo -v q

# sum_thread <profile> <thread name>: the summed event count (second sample type) of that thread's samples.
sum_thread() {
  go tool pprof -raw "$1" 2>/dev/null | awk -v want="$2" '
    /^Samples:/ { s = 1; next }
    s && /^[A-Z][a-z]+:?$/ { s = 0 }
    s && $2 ~ /^[0-9]+:?$/ && $3 != "" { v = $2; sub(":", "", v); pending = v; next }
    s && /thread_name:\[/ { n = $0; sub(/.*thread_name:\[/, "", n); sub(/\].*/, "", n); if (n == want) total += pending; pending = 0 }
    END { printf "%d\n", total }'
}

failed=0
printf '%-8s %-20s %-6s %15s %15s %8s\n' mode event thread profile counter diff
for mode in jit aot; do
  for ev in "${events[@]}"; do
    out="$work/out-$mode-$ev"
    if [ "$mode" = jit ]; then run=(dotnet "$work/jit/ProfileCheck.dll"); else run=("$work/aot/ProfileCheck"); fi
    if ! "${run[@]}" "$out" --event "$ev" > "$work/log" 2>&1; then
      printf '%-8s %-20s FAILED: %s\n' "$mode" "$ev" "$(tail -3 "$work/log" | tr '\n' ' ')"
      failed=1
      continue
    fi
    period="$(go tool pprof -raw "$out/event.pb.gz" 2>/dev/null | sed -nE 's/^Period: ([0-9]+).*/\1/p')"
    while read -r thread rest; do
      counter="$(sed -nE 's/.*count=([0-9]+).*/\1/p' <<< "$rest")"
      profile="$(sum_thread "$out/event.pb.gz" "$thread")"
      verdict="$(awk -v p="$profile" -v c="$counter" -v t="$period" 'BEGIN {
        d = p - c; if (d < 0) d = -d; slack = c * 0.05; if (slack < 3 * t) slack = 3 * t
        printf "%+.2f%% %s", (c > 0 ? (p - c) * 100 / c : 0), (d <= slack ? "ok" : "BAD") }')"
      printf '%-8s %-20s %-6s %15s %15s %s\n' "$mode" "$ev" "$thread" "$profile" "$counter" "$verdict"
      [[ "$verdict" == *ok ]] || failed=1
    done < "$out/expected.txt"
    go tool pprof -comments "$out/event.pb.gz" 2>/dev/null | grep -E 'throttled|user space' | sed 's/^/           /' | head -2
  done
done
[ "$failed" = 0 ] && echo "all events match" || { echo "some events do not match (see BAD / FAILED above)"; exit 1; }
