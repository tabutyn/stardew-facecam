# Farmer FaceCam inference build

## What changed

The CPU inference engine is linked into FaceCamNative. Every player ZIP in
`dist/0.2.2` contains one mod folder, the three unmodified models,
the canonical mesh, native code, artwork and notices. There is no runtime
installer. The signed test build from before this change is a different
binary and must not be promoted as this build.

The former Google LiteRT DLL and the two prebuilt TensorFlow Lite libraries
are absent. FaceCam now uses XNNPACK directly. This is a fixed-model engine
for the mod's three graphs. It cannot execute arbitrary TFLite models.
It does not link the TensorFlow interpreter, Eigen, Ruy, Abseil or FlatBuffers.

## How to audit or reproduce it

1. Follow the platform build steps in [README.md](README.md). The first
   developer build downloads six source archives. Subsequent Windows
   `-Offline` builds can use the same cache. Players never run the builder.
2. [The lockfile](licenses/inference-sources.json) records the GitHub repository,
   full commit ID and SHA-256 of each archive. Construct the archive URL as
   `https://codeload.github.com/REPOSITORY/tar.gz/COMMIT`.
   [build_inference.py](tools/build_inference.py) verifies each archive
   before extracting regular files into a fresh build tree. It reproduces the
   notice text from those sources and compares it byte for byte with the
   checked-in [license inventory](licenses/Runtime-Notices.txt).
3. [compile_models.py](tools/compile_models.py) checks the model hashes
   pinned in [build.ps1](build.ps1), reads tensor metadata and emits
   `plans.inc`. Only graph instructions, offsets, dimensions and checksums
   are generated. The model weights stay in Google's original files.
   Different models require a fresh review, graph generation and rebuild.
4. [CMake](cmake/inference.cmake) points each dependency at the verified
   source directories and requests a static CPU build with JIT, benchmarks
   and upstream tests disabled. [inference.cpp](native/inference.cpp)
   checks model length and CRC before reading any weights at runtime.
   CRC detects accidental changes. Archive SHA-256 is the release integrity check.
5. Inspect the extracted package and native imports. Use `dumpbin /dependents`
   on Windows, `readelf -d` on Linux and `otool -L` on macOS. The output
   should have no runtime library dependency on LiteRT, TensorFlow or XNNPACK.
   Retain the platform compiler notices for cross-compiled artifacts.

## Redistribution record

| Input | License treatment |
| --- | --- |
| [XNNPACK](https://github.com/google/XNNPACK/blob/bfea23551ac47c9d71b82120b299ff6173fc9097/LICENSE) and [cpuinfo](https://github.com/pytorch/cpuinfo/blob/ef634603954d88d2643d5809011288b890ac126e/LICENSE) | Retain BSD license, attribution, conditions and disclaimer. Respect the non-endorsement clauses. |
| [pthreadpool](https://github.com/Maratyszcza/pthreadpool/blob/4fe0e1e183925bf8cfa6aae24237e724a96479b8/LICENSE) and cpuinfo's bundled clog | The notice file also includes these BSD-style licenses. |
| FP16, FXdiv and PSimd | Include all three MIT notices, including header dependencies. |
| MediaPipe detector, landmarks, segmentation and canonical mesh | Preserve the original files and Apache 2.0 terms. See [model evidence](OPEN_SOURCE.md#model-evidence). |
| WebM VP8, stb and compiler support | See [NOTICES.txt](NOTICES.txt) and the license files in the platform package. |

The previous uncertainty about the exact Eigen revision in a precompiled
interpreter does not apply to this dependency set. The older bundles still
have their earlier restrictions. Do not substitute their libraries into these
packages. The review covers the recorded inputs and is not a legal opinion.

## Numerical verification

The production driver maps the pinned models' 549 operations to XNNPACK.
FP16 constants are expanded once. The segmentation attention sums are
expressed as means times the reduction length. Nearest-neighbor upscaling
uses broadcast copies. The three original graphs provide the reference.

For an independent comparison, build the optional `inference_probe` CMake
target. Run it with a model directory and output path, then supply a local
reference C library to the comparison script. It is used only by the test.
No comparison binary or fixture is shipped to players.

```sh
cmake --build BUILD_DIRECTORY --target inference_probe
BUILD_DIRECTORY/inference_probe MODEL_DIRECTORY result.bin
python3 tools/compare_inference.py REFERENCE_LIBRARY MODEL_DIRECTORY result.bin
```

On Linux the test compared all 1,229,559 values across three inputs per
model against the previous TensorFlow Lite 2.17.1 C runtime. Maximum
absolute errors were 0.000432 for detection, 0.000107 for landmarks and
0.000082 for segmentation, rounded up. Windows and Linux native fixture
runs each produced 30 fresh tracked frames and 30 moving meshes, with
no tracking interruptions. These synthetic checks do not qualify a physical
camera, a notarized Mac download or live multiplayer.
