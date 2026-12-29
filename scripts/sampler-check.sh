#!/usr/bin/env bash
# Compares the cpu profile of samples/SamplerCheck with the CPU time the OS counted for each function.
#   scripts/sampler-check.sh [runtime|auto|os] [scenario,...]
# CHECK=1: fail when a profile that says Ok, or that its total and thread times are right, has a function of 100 ms or more (or 300 samples of the macOS sampler) outside 0.75 to 1.3 of its CPU time
#          (that is what they say of long functions, and ordinary and parallel always with "os"; scenarios made of functions under a millisecond are not for this).
# KEEP=1:  leave the profiles in the temporary directory and print it.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
sampler="${1:-auto}"
out="$(mktemp -d)"
dotnet build "$root/samples/SamplerCheck" -c Release --nologo -v q -o "$out/bin" >/dev/null
dotnet "$out/bin/SamplerCheck.dll" "$out" --sampler "$sampler" ${2:+--scenario "$2"} | tee "$out/said.txt" | cut -c1-110
bad=0
# Long functions have to be right with the OS sampler whatever the profile says of itself.
means_it() { grep -Eq "^$1: (Ok|.*RuntimeSampler: How to read this cpu profile: trust the total, the time of each thread, and functions that run for 300 ms)" "$out/said.txt" || [[ "$sampler $1" =~ ^os\ (ordinary|parallel)$ ]]; }
for expected in "$out"/*.expected.txt; do
  name="$(basename "$expected" .expected.txt)"
  profile="$out/$name.cpu.pb.gz"
  top="$(go tool pprof -top -cum -nodecount=3000 -nodefraction=0 -unit=ms "$profile" 2>/dev/null)"
  total="$(sed -nE 's/.*Total samples = ([0-9.]+)ms.*/\1/p' <<<"$top")"
  echo "== $name ($sampler)"
  printf '%-24s %10s %10s %8s\n' function "OS ms" "profile ms" ratio
  # A function with less than 300 samples can be off by more than that by chance: the macOS sampler looks at the threads
  # less often on a slow machine, so there it is told from the samples of the whole profile. (With 150 a runner that
  # gave the app a fifth of its usual CPU time had a function of 158 samples at 0.71.)
  enough=100
  if go tool pprof -comments "$profile" 2>/dev/null | grep -q "looked at every"; then
    samples="$(go tool pprof -top -sample_index=samples "$profile" 2>/dev/null | sed -nE 's/.*Total samples = ([0-9]+).*/\1/p')"
    enough="$(awk -v n="${samples:-0}" -v ms="$total" 'BEGIN { e = n > 0 ? 300 * ms / n : 1e9; print (e > 100 ? e : 100) }')"
  fi
  while read -r fn ref; do
    case "$fn" in
      "[elapsed]") continue ;;
      "[process]") got="$total" ;;
      *) got="$(awk -v f="Work.$fn" '$NF == f { sub(/ms$/, "", $4); print $4; exit }' <<<"$top")" ;;
    esac
    awk -v f="$fn" -v r="$ref" -v g="${got:-0}" 'BEGIN { printf "%-24s %10.0f %10.0f %8s\n", f, r, g, (r >= 5 ? sprintf("%.2f", g / r) : "-") }'
    if [ -n "${CHECK:-}" ] && [ "$fn" != "[process]" ] && means_it "$name" &&
       ! awk -v r="$ref" -v g="${got:-0}" -v e="$enough" 'BEGIN { exit !(r < e || (g >= 0.75 * r && g <= 1.3 * r)) }'; then
      echo "FAIL: $name: $fn has ${got:-0} ms in the profile for $ref ms of CPU time"
      bad=1
    fi
  done <"$expected"
  go tool pprof -comments "$profile" 2>/dev/null | grep '^dotnet-pprof cpu:' || true
  awk -v f="[cpu time without a sample]" '$NF == "sample]" { print "unsampled:", $4 }' <<<"$top"
  echo "top: $(awk 'f && NF { print $2, $NF; exit } /flat%/ { f = 1 }' <(go tool pprof -top -unit=ms "$profile" 2>/dev/null))"
done
[ -n "${KEEP:-}" ] && echo "kept: $out" || rm -rf "$out"
exit "$bad"
