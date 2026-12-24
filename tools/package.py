#!/usr/bin/env python3
"""Prepare pinned Unix inputs and build allowlisted FaceCam archives."""
import argparse
import hashlib
import json
import re
import subprocess
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
VERSION = json.loads((ROOT / 'mod/manifest.json').read_text(encoding='utf-8'))['Version']
DIST = ROOT / 'dist' / VERSION
MODELS = ('face.tflite', 'face_landmark.tflite', 'selfie.tflite', 'canonical_face_model.obj')
ART = [name + suffix + '.png' for name in ('swept-hair', 'straw-hat')
       for suffix in ('', '-front', '-back')]
# Keep a single set of pins for shared Windows and Unix dependencies.
PINS = {n: (h.lower(), u) for n, h, u in re.findall(
    r"Get-VerifiedDependency '([^']+)' '([A-Fa-f0-9]{64})' '(https://[^']+)'",
    (ROOT / 'build.ps1').read_text(encoding='utf-8'))}


def checked(path, expected):
    if hashlib.sha256(path.read_bytes()).hexdigest() != expected:
        raise ValueError(f'SHA-256 mismatch for {path.name}')
    return path


def fetch(path, digest, url):
    if not path.exists():
        path.parent.mkdir(exist_ok=True, parents=True)
        temp = path.with_suffix(path.suffix + '.part')
        subprocess.run(['curl', '-fsSL', '--retry', '3', '--proto', '=https',
                        '--proto-redir', '=https', url, '-o', str(temp)], check=True)
        checked(temp, digest).replace(path)
    return checked(path, digest)


def prepare(platform, native, cache):
    for name in (*MODELS, 'model-LICENSE.txt', 'portrait.jpg', 'vpx.tar.gz'):
        fetch(cache / name, *PINS[name])


def write_archive(name, prefix, files, check_dir=None):
    DIST.mkdir(exist_ok=True, parents=True)
    destination = DIST / name
    temp = destination.with_suffix('.zip.part')
    with zipfile.ZipFile(temp, 'w') as z:
        for archive_path, source in sorted(files.items()):
            if source.is_symlink() or not source.is_file():
                raise ValueError(f'Expected regular file at {source}')
            info = zipfile.ZipInfo(prefix + '/' + archive_path)
            info.create_system = 3
            executable = archive_path.endswith(('/MacOS/FaceCamCamera', '.sh'))
            info.external_attr = (0o100755 if executable else 0o100644) << 16
            z.writestr(info, source.read_bytes(), compress_type=zipfile.ZIP_DEFLATED)
    with zipfile.ZipFile(temp) as z:
        if z.testzip() is not None or len(z.infolist()) != len(files):
            raise ValueError('Invalid archive')
        if check_dir:
            z.extractall(check_dir)
            for info in z.infolist():
                (check_dir / info.filename).chmod((info.external_attr >> 16) & 0o777)
    temp.replace(destination)
    print(name, len(files), 'files', hashlib.sha256(destination.read_bytes()).hexdigest())


def source_archive():
    files = {p: ROOT / p for p in ('.gitattributes', '.gitignore', 'LICENSE', 'README.md',
                                    'INSTALL.txt', 'NOTICES.txt', 'OPEN_SOURCE.md', 'MAC_SIGNING.md', 'build.ps1',
                                    'mod/config.json', 'mod/manifest.json', 'third_party/stb_image.h',
                                    'tools/package.py', 'tools/build-vpx.sh', 'tools/build-unix.sh',
                                    'tools/render-straw-hat.mjs', 'native/mac/Info.plist', 'native/mac/Camera.entitlements', 'tools/sign-macos.py',
                                    'tools/compile_models.py', 'tools/build_inference.py',
                                    'tools/compare_inference.py', 'tests/inference_probe.cpp',
                                    'cmake/inference.cmake', 'RUNTIME_AUDIT.md', 'licenses/inference-sources.json')}
    for pattern in ('mod/*.cs', 'mod/*.csproj', 'tests/*.cs', 'tests/*.csproj',
                    'native/CMakeLists.txt', 'native/*.hpp', 'native/*.cpp', 'native/video/*.cpp',
                    'native/video/*.hpp', 'native/mac/*.m', 'cmake/video-dependencies.cmake',
                    'cmake/vpx-win64/*', 'licenses/*.txt'):
        for path in ROOT.glob(pattern):
            if path.suffix not in ('.cs', '.csproj', '.hpp', '.cpp', '.c', '.h', '.asm', '.txt', '.md', '.cmake', '.m'):
                raise ValueError(f'Unexpected path {path}')
            files[path.relative_to(ROOT).as_posix()] = path
    for name in ART:
        files['assets/' + name] = ROOT / 'assets' / name
    for name in ('farmer-facecam-cover.png', 'facecam-menu.png', 'farmer-front.png', 'farmer-profile.png'):
        files['docs/screenshots/' + name] = ROOT / 'docs/screenshots' / name
    write_archive(f'StardewFaceCam-Source-{VERSION}.zip', 'stardew-facecam', files)


def package(platform, native, cache, check_dir):
    files = {name: ROOT / name for name in ('LICENSE', 'INSTALL.txt', 'NOTICES.txt')}
    files['manifest.json'] = ROOT / 'mod/manifest.json'
    files['FaceCam.dll'] = ROOT / 'mod/bin/Release/net6.0/FaceCam.dll'
    for name in ART:
        files['assets/' + name] = ROOT / 'assets' / name
    for name in MODELS:
        files['assets/' + name] = checked(cache / name, PINS[name][0])
    for name in ('libvpx-LICENSE.txt', 'libvpx-PATENTS.txt', 'stb-LICENSE.txt'):
        files['licenses/' + name] = ROOT / 'licenses' / name
    files['licenses/model-LICENSE.txt'] = checked(cache / 'model-LICENSE.txt', PINS['model-LICENSE.txt'][0])
    for name in ('Runtime-Notices.txt', 'inference-sources.json'):
        files['licenses/' + name] = ROOT / 'licenses' / name
    # Cross-built Mac packages carry their compiler runtime notices.
    for name in ('LLVM-libcxx.txt', 'LLVM-libcxxabi.txt', 'LLVM-libunwind.txt', 'Zig-LICENSE.txt'):
        if (native / name).is_file():
            files['licenses/' + name] = native / name
    if platform == 'macos':
        label = 'macOS-Universal'
        lib = 'libFaceCamNative.dylib'
        for path in ('Info.plist', 'MacOS/FaceCamCamera', '_CodeSignature/CodeResources'):
            path = 'FaceCamCamera.app/Contents/' + path
            files['assets/' + path] = native / path
    else:
        label = 'Linux-x64'
        lib = 'libFaceCamNative.so'
    files['assets/' + lib] = native / lib
    write_archive(f'StardewFaceCam-{label}.zip', 'FarmerFaceCam', files, check_dir)


if __name__ == '__main__':
    cli = argparse.ArgumentParser(description=__doc__)
    commands = cli.add_subparsers(dest='command', required=True)
    commands.add_parser('source')
    for action in ('prepare', 'package'):
        command = commands.add_parser(action)
        command.add_argument('platform', choices=('linux','macos'))
        command.add_argument('native', type=Path)
        command.add_argument('--cache', type=Path, default=ROOT / '.build/cache')
        if action == 'package':
            command.add_argument('--check-dir', type=Path)
    args = cli.parse_args()
    if args.command == 'source':
        source_archive()
    elif args.command == 'prepare':
        prepare(args.platform, args.native, args.cache)
    else:
        package(args.platform, args.native, args.cache, args.check_dir)
