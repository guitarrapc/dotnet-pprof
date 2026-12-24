#!/usr/bin/env bash
# Compares the cpu profile of samples/SamplerCheck with the CPU time the OS counted for each function.
#   scripts/sampler-check.sh [runtime|auto|os] [scenario,...]
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
sampler="${1:-auto}"
out="$(mktemp -d)"
dotnet build "$root/samples/SamplerCheck" -c Release --nologo -v q -o "$out/bin" >/dev/null
dotnet "$out/bin/SamplerCheck.dll" "$out" --sampler "$sampler" ${2:+--scenario "$2"} | cut -c1-110
for expected in "$out"/*.expected.txt; do
  name="$(basename "$expected" .expected.txt)"
  profile="$out/$name.cpu.pb.gz"
  top="$(go tool pprof -top -cum -nodecount=3000 -unit=ms "$profile" 2>/dev/null)"
  total="$(sed -nE 's/.*Total samples = ([0-9.]+)ms.*/\1/p' <<<"$top")"
  echo "== $name ($sampler)"
  printf '%-24s %10s %10s %8s\n' function "OS ms" "profile ms" ratio
  while read -r fn ref; do
    case "$fn" in
      "[elapsed]") continue ;;
      "[process]") got="$total" ;;
      *) got="$(awk -v f="Work.$fn" '$NF == f { sub(/ms$/, "", $4); print $4; exit }' <<<"$top")" ;;
    esac
    awk -v f="$fn" -v r="$ref" -v g="${got:-0}" 'BEGIN { printf "%-24s %10.0f %10.0f %8s\n", f, r, g, (r >= 5 ? sprintf("%.2f", g / r) : "-") }'
  done <"$expected"
  go tool pprof -comments "$profile" 2>/dev/null | grep '^dotnet-pprof cpu:' || true
  awk -v f="[cpu time without a sample]" '$NF == "sample]" { print "unsampled:", $4 }' <<<"$top"
  echo "top: $(awk 'f && NF { print $2, $NF; exit } /flat%/ { f = 1 }' <(go tool pprof -top -unit=ms "$profile" 2>/dev/null))"
done
[ -n "${KEEP:-}" ] && echo "kept: $out" || rm -rf "$out"
