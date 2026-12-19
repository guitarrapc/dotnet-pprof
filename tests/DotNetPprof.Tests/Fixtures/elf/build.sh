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
