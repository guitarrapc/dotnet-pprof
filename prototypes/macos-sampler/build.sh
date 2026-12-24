#!/bin/sh
# Universal dylib; ad-hoc signed by the linker (arm64 needs a signature).
set -eu
cd "$(dirname "$0")"
clang -std=c11 -O2 -Wall -Wextra -fno-omit-frame-pointer -fvisibility=hidden -arch arm64 -arch x86_64 -mmacosx-version-min=12.0 \
  -dynamiclib -Wl,-bind_at_load -install_name @rpath/libdpp_sampler.dylib -o libdpp_sampler.dylib dpp_sampler.c
codesign -dv libdpp_sampler.dylib 2>&1 | grep -E 'Signature|flags' || true
ls -l libdpp_sampler.dylib
