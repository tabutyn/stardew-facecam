# libvpx Windows x64 configuration

Generated from unmodified [libvpx v1.17.0](https://github.com/webmproject/libvpx/tree/v1.17.0).
Archive SHA256: `1020f184046187baa2985dbde38e0691f49c44088bca7a1842b0236c6081dc0a`.
The CMake dependency checks this hash before extraction. An explicit
`FETCHCONTENT_SOURCE_DIR_VPX` override is for a locally verified source cache.

Reproduce in a separate empty build directory under WSL, with `source` pointing
to the verified extracted source directory:

```sh
"$source/configure" --target=x86_64-win64-vs18 --disable-vp9 \
  --disable-x86-asm --disable-examples --disable-tools --disable-docs \
  --disable-unit-tests --disable-webm-io --disable-libyuv --disable-postproc \
  --enable-realtime-only --enable-static-msvcrt --enable-external-build
make -j4 CFLAGS= libvpx_srcs.txt vpx_config.asm vp8_rtcd.h \
  vpx_dsp_rtcd.h vpx_scale_rtcd.h
```

Copy `vpx_config.h`, `vpx_config.c`, `vpx_version.h`, `vp8_rtcd.h`,
`vpx_dsp_rtcd.h`, `vpx_scale_rtcd.h`, and `libvpx_srcs.txt` here. The external
build mode creates the source manifest without requiring a Windows makefile
toolchain or NASM. `video-dependencies.cmake` builds the listed C sources with
MSVC and the static CRT. Optional AVX variants have per-file architecture flags;
the generated runtime dispatch selects supported implementations.

`system_state.asm` is a local MASM adaptation of upstream
`vpx_ports/float_control_word.asm` and `vpx_ports/emms_mmx.asm`. These three system
state helpers remain required on Windows x64 even with codec assembly disabled.
The getter zero-extends its unsigned-short return; stack users include Windows
unwind metadata. No codec algorithm is changed. Retain the BSD license and
patent grant in the repository's licenses directory when distributing.
