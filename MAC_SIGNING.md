# Sign the self-contained Mac build

The CPU engine is linked into `libFaceCamNative.dylib`. The camera helper
and this one library need signatures. The earlier package with a second
inference dylib has a different hash and its signatures cannot be reused.

For a fresh release, use `--build` with the current source as described below.
The old pinned 0.2.2 test kit predates the camera throughput and tracking
fixes. Keep it out of the public downloads.

## Check the private kit

Extract the signing kit with Finder and open a terminal in its
`stardew-facecam` folder. Leave the ZIP in `dist/0.2.2` intact.
Use macOS 13 or newer with Python 3.9+, Xcode command line tools and a
Developer ID Application identity in the login keychain.

```sh
python3 tools/sign-macos.py --check
security find-identity -v -p codesigning
```

The first command checks the package fingerprint, expected camera usage,
model hashes and source notices offline. It never starts a camera. If there
are multiple Developer ID identities, set `FACECAM_IDENTITY` to the desired
certificate fingerprint. Keep signing credentials on the Mac.

## Sign a private test build

```sh
python3 tools/sign-macos.py --sign
```

This uses secure timestamps and hardened runtime. Only the app gets the
camera entitlement. It checks both architectures, signs the two items,
unpacks a fresh ZIP and verifies the signatures. Find the Developer ID
archive in `dist/0.2.2`. This step does not submit to the notary.

To compile a fresh version on a Mac, supply `--build "/path/to/SMAPI folder"`
alongside `--sign`. Use an isolated game copy. This path requires the
[developer dependencies](README.md#build-and-verify) and a local source tree.

## Notarization and live tests

Only after approval, store the Apple credentials in Keychain with
`xcrun notarytool store-credentials FaceCamNotary`. Run
`python3 tools/sign-macos.py --notarize FaceCamNotary` on the pinned kit or
append the same `--build` argument for a rebuild. This submits to Apple.
Only an accepted response permits stapling. Verify the resulting
`StardewFaceCam-macOS-Universal-Notarized.zip` with a fresh Finder download
and Gatekeeper enabled. Do not repackage it. See
[Apple's notarization guide](https://developer.apple.com/documentation/security/notarizing-macos-software-before-distribution).

Check camera access from the FaceCam tab, denial and recovery, video quality, camera shutdown and
multiplayer on real hardware. Nothing in these scripts publishes the mod.
