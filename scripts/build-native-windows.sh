#!/usr/bin/env bash
# Builds dotnet_pprof_sampler.dll (win-x64) from its C source. It needs clang, lld-link and llvm-dlltool, on any OS;
# no Windows SDK. The same input gives the same bytes.
#   scripts/build-native-windows.sh <out-dir>
set -euo pipefail
src="$(cd "$(dirname "$0")/../src/DotNetPprof/Native/Sampling/Windows/native" && pwd)"
out="${1:?out-dir}"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$out"
llvm-dlltool -m i386:x86-64 -d "$src/kernel32.def" -l "$tmp/kernel32.lib"
clang --target=x86_64-pc-windows-msvc -std=c11 -O2 -Wall -Wextra -Werror -ffreestanding -fno-stack-protector -funwind-tables -c "$src/dotnet_pprof_sampler.c" -o "$tmp/sampler.obj"
lld-link /nologo /dll /noentry /nodefaultlib /brepro /machine:x64 /nxcompat /dynamicbase /highentropyva \
  "/out:$out/dotnet_pprof_sampler.dll" "/implib:$tmp/sampler.lib" "$tmp/sampler.obj" "$tmp/kernel32.lib"
