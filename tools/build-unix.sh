#!/usr/bin/env bash
# Local builds read an isolated game/SMAPI install. Never deploy to it.
set -euo pipefail
cd "$(dirname "$0")/.."
game=$(cd "${1:?Pass the folder containing StardewModdingAPI.dll}" && pwd)
test -f "$game/StardewModdingAPI.dll" && test -f "$game/smapi-internal/0Harmony.dll" || {
  echo "Expected the SMAPI game directory" >&2
  exit 1
}
case "$(uname -sm)" in
  "Darwin arm64"|"Darwin x86_64") platform=macos; export MACOSX_DEPLOYMENT_TARGET=13.0 ;;
  "Linux x86_64") platform=linux ;;
  *) echo "Unsupported platform" >&2; exit 1 ;;
esac
work="$PWD/.build/$platform"
source_dir="$work/libvpx-1.17.0"
mkdir -p "$work/native"
python3 tools/package.py prepare "$platform" "$work/native"
python3 tools/build_inference.py .build/cache "$work/engine-sources"
tar -xzf .build/cache/vpx.tar.gz -C "$work"
export DOTNET_CLI_HOME="$PWD/.build"
dotnet build mod/FaceCam.csproj -c Release "-p:GamePath=$game" -p:EnableModDeploy=false
build_arch() {
  local arch="$1" build="$work/build-$1" vpx="$work/vpx-$1"
  local opts=()
  if [[ "$platform" == macos ]]; then
    # configure must compile and link for the same architecture.
    export CC="clang -arch $arch" CXX="clang++ -arch $arch"
    export LD="$CC" AR=ar
    opts+=("-DCMAKE_OSX_ARCHITECTURES=$arch" "-DCMAKE_CXX_COMPILER=clang++")
  fi
  bash tools/build-vpx.sh "$source_dir" "$vpx"
  cmake -S native -B "$build" -DCMAKE_BUILD_TYPE=Release \
    -DINFERENCE_ROOT="$work/engine-sources" -DVPX_SOURCE="$source_dir" -DVPX_BUILD="$vpx" "${opts[@]}"
  cmake --build "$build" --parallel "${JOBS:-3}"
}
if [[ "$platform" == macos ]]; then
  build_arch arm64
  build_arch x86_64
  lib="$work/native/libFaceCamNative.dylib"
  lipo -create "$work"/build-{arm64,x86_64}/libFaceCamNative.dylib -output "$lib"
  helper="$work/native/FaceCamCamera.app"
  mkdir -p "$helper/Contents/MacOS"
  cp native/mac/Info.plist "$helper/Contents/"
  /usr/bin/clang -fobjc-arc -fblocks -O2 -framework AppKit -framework Foundation \
    -framework AVFoundation -framework CoreMedia -framework CoreVideo \
    -arch arm64 -arch x86_64 -mmacosx-version-min=13.0 native/mac/Camera.m \
    -o "$helper/Contents/MacOS/FaceCamCamera"
  codesign --force --sign - "$helper"
  codesign --force --sign - "$lib"
  codesign --verify --strict "$helper"
  codesign --verify --strict "$lib"
else
  build_arch x86_64
  cp "$work/build-x86_64/libFaceCamNative.so" "$work/native/"
  "$work/build-x86_64/camera_test" .build/cache/portrait.jpg
fi
python3 tools/package.py package "$platform" "$work/native" --check-dir "$work/verified"
"$work/build-$(uname -m)/media_test" "$work/verified/FarmerFaceCam/assets" \
  .build/cache/portrait.jpg "$work/synthetic.bin"
echo "Fixture tests passed. See dist/0.2.2/ for the package."
