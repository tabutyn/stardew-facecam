#!/usr/bin/env python3
"""Sign a verified Farmer FaceCam test build on its developer's Mac."""
import argparse
import hashlib
import json
import os
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

from package import DIST, MODELS, PINS, ROOT, checked

INPUT = DIST / 'StardewFaceCam-macOS-Universal.zip'
# The privately tested build. Never sign arbitrary replacements in Downloads.
TEST_SHA256 = '8bc40d3369f4e1e9b043e5abdc7c995d457b147b7ba6e0fb394414f67be87b79'
ENTITLEMENTS = ROOT / 'native/mac/Camera.entitlements'
CAMERA = 'com.apple.security.device.camera'
APP = 'FaceCamCamera.app'
LIBS = ('libFaceCamNative.dylib',)


def run(*args):
    subprocess.run([str(arg) for arg in args], check=True)


def capture(*args):
    return subprocess.check_output([str(arg) for arg in args], text=True)


def stage(archive, work, expected_hash):
    checked(archive, expected_hash)
    with zipfile.ZipFile(archive) as z:
        # package.py only emits regular files below a single directory.
        seen = set()
        for row in z.infolist():
            name = row.filename
            if (not name.startswith('FarmerFaceCam/') or '\\' in name or
                    any(s in ('', '.', '..') for s in name.split('/')) or
                    (row.external_attr >> 16) not in (0o100644, 0o100755) or
                    name.casefold() in seen):
                raise ValueError(f'Unexpected entry {name}')
            seen.add(name.casefold())
            path = Path(z.extract(row, work))
            path.chmod((row.external_attr >> 16) & 0o777)
    mod = work / 'FarmerFaceCam'
    assets = mod / 'assets'
    helper = assets / APP / 'Contents'
    info = plistlib.loads((helper / 'Info.plist').read_bytes())
    manifest = json.loads((mod / 'manifest.json').read_bytes())
    if (info.get('CFBundleIdentifier') != 'com.ballrollergames.farmerfacecam.camera' or
            info.get('CFBundleExecutable') != 'FaceCamCamera' or
            manifest['Version'] != DIST.name or
            info.get('CFBundleShortVersionString') != plistlib.loads(
                (ROOT/'native/mac/Info.plist').read_bytes())['CFBundleShortVersionString'] or
            not info.get('NSCameraUsageDescription') or 'NSMicrophoneUsageDescription' in info or
            plistlib.loads(ENTITLEMENTS.read_bytes()) != {CAMERA: True}):
        raise ValueError('Review helper identity, version and camera permissions')
    for name in MODELS:
        checked(assets / name, PINS[name][0])
    if {p.name for p in assets.glob('*.dylib')} != set(LIBS):
        raise ValueError('Expected one self-contained native library')
    for filename in ('Runtime-Notices.txt', 'inference-sources.json'):
        if (mod/'licenses'/filename).read_bytes() != (ROOT/'licenses'/filename).read_bytes():
            raise ValueError('Mismatched inference provenance')
    # Update the private build instructions before signing and submission.
    guide = mod / 'INSTALL.txt'
    original = guide.read_text(encoding='utf-8')
    before, found, after = original.partition(' The helper has\n  a local signature only')
    if not found or '\n• Linux' not in after:
        raise ValueError('Review updated Mac installation instructions')
    guide.write_text(before + ' The camera helper and integrated\n'
                     '  library are signed with Developer ID. Keep macOS security enabled.\n'
                     '• Linux' + after.split('\n• Linux', 1)[1], encoding='utf-8')
    return mod


def identity():
    rows = capture('security', 'find-identity', '-v', '-p', 'codesigning')
    matches = re.findall(r'([0-9A-Fa-f]{40})\s+"(Developer ID Application: [^"]+)"', rows)
    wanted = os.environ.get('FACECAM_IDENTITY')
    if wanted:
        matches = [item for item in matches if wanted in item]
    if len(matches) != 1:
        raise ValueError('Set FACECAM_IDENTITY to one exact Developer ID Application name or SHA-1 from security find-identity -v -p codesigning')
    print('Signing with', matches[0][1])
    return matches[0][0]


def verify(mod):
    assets = mod / 'assets'
    for name in (*LIBS, APP):
        target = assets / name
        binary = target / 'Contents/MacOS/FaceCamCamera' if name == APP else target
        for arch in ('arm64', 'x86_64'):
            run('lipo', binary, '-verify_arch', arch)
        run('codesign', '--verify', '--strict', '--all-architectures', '--verbose=2', target)
    entitlements = subprocess.check_output(['codesign', '-d', '--entitlements', '-', '--xml',
                                             str(assets / APP)])
    if plistlib.loads(entitlements) != {CAMERA: True}:
        raise ValueError('Expected only the camera entitlement')


def sign(mod, certificate):
    for name in (*LIBS, APP):
        options = ['--entitlements', ENTITLEMENTS] if name == APP else []
        run('codesign', '--force', '--sign', certificate, '--timestamp', '--options',
            'runtime', *options, mod / 'assets' / name)
    verify(mod)


def make_zip(mod, path):
    run('ditto', '-c', '-k', '--sequesterRsrc', '--keepParent', mod, path)


def notarize(submission, profile, mod):
    response = json.loads(capture('xcrun', 'notarytool', 'submit', submission,
                                  '--keychain-profile', profile, '--wait', '--output-format', 'json'))
    print('Apple submission', response.get('id'), response.get('status'))
    if response.get('status') != 'Accepted':
        raise RuntimeError('Apple did not accept the submission. Inspect the submission ID with xcrun notarytool log.')
    run('xcrun', 'stapler', 'staple', mod / 'assets' / APP)


def release(mod, work, profile):
    sign(mod, identity())
    if profile:
        submission = work / 'submission.zip'
        make_zip(mod, submission)
        notarize(submission, profile, mod)
    label = 'Notarized' if profile else 'DeveloperID'
    result = work / f'StardewFaceCam-macOS-Universal-{label}.zip'
    make_zip(mod, result)
    extracted = work / 'verify'
    run('ditto', '-x', '-k', result, extracted)
    copy = extracted / mod.name
    verify(copy)
    if profile:
        helper = copy / 'assets' / APP
        run('xcrun', 'stapler', 'validate', helper)
        run('spctl', '--assess', '--type', 'execute', '--verbose=2', helper)
    destination = DIST / result.name
    result.replace(destination)
    print('Verified', destination.name, hashlib.sha256(destination.read_bytes()).hexdigest())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument('--check', action='store_true', help='Offline package checks only')
    action.add_argument('--sign', action='store_true', help='Sign and timestamp without Apple notarization')
    action.add_argument('--notarize', metavar='KEYCHAIN_PROFILE',
                        help='Sign, submit the staged ZIP to Apple, staple the app and verify')
    parser.add_argument('--build', metavar='GAME_DIRECTORY',
                        help='First rebuild from this trusted source checkout on a Mac')
    args = parser.parse_args()
    if (not args.check or args.build) and sys.platform != 'darwin':
        parser.error('Signing, notarization and Mac builds must run on macOS')
    expected = TEST_SHA256
    if args.build:
        # Only freshly generated builds can bypass the pinned private ZIP.
        run('bash', ROOT / 'tools/build-unix.sh', Path(args.build).resolve())
        expected = hashlib.sha256(INPUT.read_bytes()).hexdigest()
    if not INPUT.is_file():
        parser.error(f'Place the original Mac ZIP at {INPUT} or use --build')
    with tempfile.TemporaryDirectory(prefix='sign-', dir=None if args.check else DIST) as temp:
        work = Path(temp)
        local = work / 'input.zip'
        shutil.copyfile(INPUT, local)
        mod = stage(local, work, expected)
        print('Verified package, camera permissions, source records and model hashes')
        if not args.check:
            release(mod, work, args.notarize)


if __name__ == '__main__':
    main()
