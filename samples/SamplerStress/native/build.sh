#!/usr/bin/env bash
# Builds dpp_heap_walk.dll (win-x64), which only SamplerStress uses, next to its source. Needs clang, lld-link and
# llvm-dlltool (LLVM 18 made the file in the repository), on any OS; no Windows SDK.
set -euo pipefail
src="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
tool() { if command -v "$1-18" >/dev/null; then echo "$1-18"; else echo "$1"; fi; }
"$(tool llvm-dlltool)" -m i386:x86-64 -d "$src/kernel32.def" -l "$tmp/kernel32.lib"
"$(tool llvm-dlltool)" -m i386:x86-64 -d "$src/ntdll.def" -l "$tmp/ntdll.lib"
"$(tool clang)" --target=x86_64-pc-windows-msvc -std=c11 -O2 -Wall -Wextra -Werror -ffreestanding -fno-stack-protector -funwind-tables -c "$src/heap_walk.c" -o "$tmp/heap_walk.obj"
"$(tool lld-link)" /nologo /dll /noentry /nodefaultlib /brepro /machine:x64 /nxcompat /dynamicbase /highentropyva \
  "/out:$src/dpp_heap_walk.dll" "/implib:$tmp/heap_walk.lib" "$tmp/heap_walk.obj" "$tmp/kernel32.lib" "$tmp/ntdll.lib"
