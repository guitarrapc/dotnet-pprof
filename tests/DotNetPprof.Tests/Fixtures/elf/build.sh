#!/usr/bin/env bash
# Builds the ELF fixtures (Linux x86-64, gcc, binutils) and the symbol list the tests compare with.
#   fixture          the binary with its symbols (.symtab) and a GNU build id
#   fixture.stripped the same binary stripped, with a .gnu_debuglink to fixture.debug
#   fixture.debug    the separate debug file (objcopy --only-keep-debug), like NativeAOT's .dbg
#   fixture.nm       "address size name" of every function symbol (nm), the expected values
set -euo pipefail
cd "$(dirname "$0")"
gcc -O1 -g -fno-omit-frame-pointer -Wl,--build-id=sha1 -o fixture fixture.c
objcopy --only-keep-debug fixture fixture.debug
objcopy --strip-all --add-gnu-debuglink=fixture.debug fixture fixture.stripped
nm -S --defined-only fixture | awk '$3 ~ /^[tT]$/ { print $1, $2, $4 }' > fixture.nm
readelf -n fixture | sed -nE 's/.*Build ID: ([0-9a-f]+).*/\1/p' > fixture.buildid
readelf -lW fixture | awk '$1 == "LOAD" { print $2, $3, $5 }' > fixture.load

# Source lines (DWARF .debug_line):
#   fixture.dwarf4    the same program with DWARF 4 (NativeAOT writes version 4; gcc's default is 5)
#   fixture.zdebug    the debug file with zlib-compressed sections (SHF_COMPRESSED), as some distributions ship
#   fixture.lines / fixture.dwarf4.lines   "address file line" of every function byte (addr2line), the expected values
gcc -O1 -gdwarf-4 -fno-omit-frame-pointer -Wl,--build-id=sha1 -o fixture.dwarf4 fixture.c
objcopy --compress-debug-sections=zlib fixture.debug fixture.zdebug
lines() {
  nm -S --defined-only "$1" | awk '$3 ~ /^[tT]$/ { print $1, $2 }' | while read -r start size; do
    for ((a = 16#$start; a < 16#$start + 16#$size; a++)); do printf '%x\n' "$a"; done
  done | addr2line -a -e "$1" | paste - - | sed -E 's/^0x0*([0-9a-f]+)\t/\1 /; s/ \(discriminator [0-9]+\)//; s/:([0-9?]+)$/ \1/'
}
lines fixture > fixture.lines
lines fixture.dwarf4 > fixture.dwarf4.lines
