#!/usr/bin/env bash
# Builds libdotnet_pprof_sampler.dylib (arm64 and x64) from its C source. It needs clang and lld, on any OS; no Apple SDK.
# The same source gives the same bytes with LLVM 18, which made the files in the repository (CI compares them); on
# Ubuntu: apt-get install clang-18 lld-18.
#   scripts/build-native-macos.sh <out-dir>     writes <out-dir>/osx-arm64/... and <out-dir>/osx-x64/...
#   scripts/build-native-macos.sh --check-abi   on a Mac: compares our declarations with those of Apple's SDK
set -euo pipefail
src="$(cd "$(dirname "$0")/../src/DotNetPprof/Native/Sampling/MacOS/native" && pwd)"
if [ "${1:-}" = --check-abi ]; then
  for arch in arm64 x86_64; do clang -arch "$arch" -std=c11 -Wall -Werror -fsyntax-only "$src/check_abi.c"; done
  echo "ok: macos_abi.h is the SDK's"
  exit
fi
out="${1:?out-dir}"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
tool() { if command -v "$1-18" >/dev/null; then echo "$1-18"; else echo "$1"; fi; }
for rid in osx-arm64 osx-x64; do
  arch=arm64; [ $rid = osx-x64 ] && arch=x86_64
  mkdir -p "$out/$rid"
  "$(tool clang)" "--target=$arch-apple-macos12" -std=c11 -O2 -Wall -Wextra -Werror -ffreestanding -fno-stack-protector \
    -fvisibility=hidden -c "$src/dotnet_pprof_sampler.c" -o "$tmp/$arch.o"
  # Chained fixups: the loader binds every symbol at load, so none is looked up while a thread is suspended.
  "$(tool ld64.lld)" -arch "$arch" -platform_version macos 12.0 12.0 -dylib -adhoc_codesign -fixup_chains -dead_strip \
    -install_name @rpath/libdotnet_pprof_sampler.dylib -o "$out/$rid/libdotnet_pprof_sampler.dylib" "$tmp/$arch.o" "$src/libSystem.tbd"
done
