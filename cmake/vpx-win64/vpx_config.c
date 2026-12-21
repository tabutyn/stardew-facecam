/* Copyright (c) 2011 The WebM project authors. All Rights Reserved. */
/*  */
/* Use of this source code is governed by a BSD-style license */
/* that can be found in the LICENSE file in the root of the source */
/* tree. An additional intellectual property rights grant can be found */
/* in the file PATENTS.  All contributing project authors may */
/* be found in the AUTHORS file in the root of the source tree. */
#include "vpx/vpx_codec.h"
static const char* const cfg = "--target=x86_64-win64-vs18 --disable-vp9 --disable-x86-asm --disable-examples --disable-tools --disable-docs --disable-unit-tests --disable-webm-io --disable-libyuv --disable-postproc --enable-realtime-only --enable-static-msvcrt --enable-external-build";
const char *vpx_codec_build_config(void) {return cfg;}
