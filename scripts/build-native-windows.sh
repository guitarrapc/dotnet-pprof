#!/usr/bin/env bash
# Builds dotnet_pprof_sampler.dll (win-x64) from its C source. It needs clang, lld-link and llvm-dlltool, on any OS;
# no Windows SDK. The same source gives the same bytes with LLVM 18, which made the file in the repository (CI compares
# them); on Ubuntu: apt-get install clang-18 lld-18 llvm-18.
#   scripts/build-native-windows.sh <out-dir>
set -euo pipefail
src="$(cd "$(dirname "$0")/../src/DotNetPprof/Native/Sampling/Windows/native" && pwd)"
out="${1:?out-dir}"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$out"
tool() { if command -v "$1-18" >/dev/null; then echo "$1-18"; else echo "$1"; fi; }
"$(tool llvm-dlltool)" -m i386:x86-64 -d "$src/kernel32.def" -l "$tmp/kernel32.lib"
"$(tool clang)" --target=x86_64-pc-windows-msvc -std=c11 -O2 -Wall -Wextra -Werror -ffreestanding -fno-stack-protector -funwind-tables -c "$src/dotnet_pprof_sampler.c" -o "$tmp/sampler.obj"
"$(tool lld-link)" /nologo /dll /noentry /nodefaultlib /brepro /machine:x64 /nxcompat /dynamicbase /highentropyva \
  "/out:$out/dotnet_pprof_sampler.dll" "/implib:$tmp/sampler.lib" "$tmp/sampler.obj" "$tmp/kernel32.lib"
