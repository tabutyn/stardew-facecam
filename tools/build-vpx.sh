#!/usr/bin/env bash
# Standalone static VP8. No dependency on a distribution's libvpx ABI.
set -euo pipefail
src=$(cd "$1" && pwd)
mkdir -p "$2"
cd "$2"
"$src/configure" --target=generic-gnu --enable-pic --enable-static --disable-shared \
    --disable-examples --disable-tools --disable-docs --disable-unit-tests \
    --disable-vp9 --disable-webm-io --disable-libyuv --disable-postproc \
    --enable-realtime-only --disable-runtime-cpu-detect
make -j "${JOBS:-3}" libvpx.a
