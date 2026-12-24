![Farmer FaceCam for Stardew Valley — a farmer in profile beside a wireframe face preview at sunset.](docs/screenshots/farmer-facecam-cover.png)

# Farmer FaceCam

Farmer FaceCam puts your live webcam face on your Stardew Valley farmer. Smile, tilt your head or turn to the side and your farmer’s face, hair and hat move with you.

**[Download on Nexus Mods](https://www.nexusmods.com/stardewvalley/mods/57663?tab=files)** · [Watch the 30-second demo](#see-it-in-action) · [Installation](#using-a-compiled-build)

**0.2.2 beta** · Stardew Valley 1.6.15 · SMAPI 4.5.2 · Windows x64, Linux x64 and macOS 13+ (Intel and Apple Silicon)

## See it in action

https://github.com/user-attachments/assets/a11aca5f-efae-42e0-9fb6-f951d598e9be

The demo opens with the webcam feed, 3D mesh and farmer preview. At **0:10**, watch the farmer smile, tilt the Straw Hat and turn in profile. [Watch on YouTube](https://youtu.be/JV9NjegnfiQ)

### Screenshots

| Smile and head tilt | Side profile |
|:---:|:---:|
| ![A smiling farmer tilts the Straw Hat outside the farmhouse.](docs/screenshots/farmer-front.png) | ![The farmer faces right with the live face in profile under the pixel hair and hat.](docs/screenshots/farmer-profile.png) |

![The FaceCam tab shows the webcam feed, reconstructed face mesh, fitting controls and farmer preview.](docs/screenshots/facecam-menu.png)

## Project status

Single-player tests on Windows, Debian 13 and an Apple Silicon Mac confirmed live webcam tracking. The universal macOS download is signed with Developer ID and notarized by Apple. The Mac helper and library passed signature checks for both Apple Silicon and Intel.

**Steam co-op is experimental.** Simulated two- and four-player sessions passed. [Testing with separate Steam clients](#live-qualification-still-needed) is still pending.

## Using a compiled build

Choose the [Nexus Mods download for your operating system](https://www.nexusmods.com/stardewvalley/mods/57663?tab=files). Each ZIP includes the models, native libraries and platform-specific instructions in `INSTALL.txt`. No setup script is required.

1. Close Stardew Valley and install [SMAPI](https://smapi.io/) in your Steam game folder. Follow the installer’s Steam launch instructions for your platform.
2. Unzip the player build for your operating system. Move the entire `FarmerFaceCam` folder into the game’s `Mods` folder. You should see `Mods/FarmerFaceCam/manifest.json` alongside `FaceCam.dll` and the `assets` folder.
3. Launch the game through Steam and look for `FaceCam ready` in the SMAPI console. SMAPI creates `config.json` on first launch.
4. Load a farm, open the game menu and select **FaceCam** just left of Exit. Check **Camera** to start. The tab saves changes to video scale, hair scale, hat scale, hat height and hair height automatically.

**Camera starts off each session.** In single-player, the preview stays private. In Steam co-op, turning on Camera shares a cutout of your head with other FaceCam players on the same map. The raw webcam preview stays on your device. Reopen the tab to check sharing status or stop the camera.

To upgrade, move the old `FarmerFaceCam` folder outside `Mods` while the game is closed. Install the new folder, then copy your old `config.json` and any existing `fit.json` into it before launching.

## Build and verify

The GitHub source ZIP contains the code and artwork for building the mod. The [source tree guide](INSTALL.txt) describes local developer builds. See the [inference build record](RUNTIME_AUDIT.md) for source hashes, attributions and verification.

BallRoller Games licenses the original project under [MIT](LICENSE). See the [distribution notes](OPEN_SOURCE.md) and [Mac signing guide](MAC_SIGNING.md).

### Windows x64

Use PowerShell 7.3+, Visual Studio 2022 Build Tools with desktop C++ and the Windows SDK, CMake 3.24+, Ninja, Python 3.9+ and the .NET 8 SDK. The mod targets the game's .NET 6 runtime.

```powershell
./build.ps1 -GamePath 'C:\path\to\Stardew Valley'
./build.ps1 -Offline
```

The first command copies five reference assemblies from the game into the ignored `.build` directory. It downloads and verifies the pinned SMAPI installer, libvpx and XNNPACK source archives, the detection, landmark and segmentation models, the canonical MediaPipe face mesh, license texts and a test-only MediaPipe portrait. It extracts the Windows SMAPI files without running the installer. Subsequent offline builds use the cached assemblies and restored .NET packs. Both commands rebuild, extract and test the archive before publishing `dist/0.2.2/StardewFaceCam-Windows-x64.zip`. Neither writes to the game directory.

Use `-WorkRoot` to choose a separate build cache. The offline option requires the same cache as the first build.

### Linux x86-64 and macOS 13 or newer

Use Bash, CMake 3.24+, a C++20 compiler, make, tar, Python 3.9+ and the .NET 8 SDK. On a Mac use Xcode command line tools. Point the builder at an isolated SMAPI 4.5.2 game folder containing StardewModdingAPI.dll, the game assemblies and smapi-internal. On macOS this is normally the Contents/MacOS directory inside the game bundle.

```sh
bash tools/build-unix.sh "/path/to/SMAPI game directory"
```

The builder reads references without deploying, verifies pinned inputs, runs native fixture tests and packages the mod in `dist/0.2.2`. The Mac helper requests AVFoundation access in its own application, with no changes to the game bundle. A local ad hoc signature is used for testing. The Linux backend reads the first compatible V4L2 camera using memory-mapped YUYV or MJPEG buffers. The portable Linux package needs glibc 2.34+. A native build also depends on the build host's C library.

### Video pipeline

The camera and VP8 sources adapted from BallRoller live in `native/video`. The worker runs BlazeFace, Face Mesh and Selfie Multiclass on the CPU, clears RGB and alpha outside the detected head, and encodes a 128×128 texture at up to 30 frames per second. The camera keeps only the newest available sample. The capture queue requests up to 30 FPS. The segmenter uses up to four CPU threads. A separate worker finds the face and fits landmarks. It publishes a local yaw measurement before segmentation, with at most one unprocessed sample in the queue. A masked frame uses the landmarks from that exact capture, mirrored using the canonical topology. Projection overlaps the next capture with a maximum of one projection in flight. Each message carries both VP8 and a run-length encoded 4-bit alpha mask. A keyframe is forced every five frames and after tracking loss. Inference uses the pinned detector's tensor dimensions and normalization. Check these before changing models.

The tracker scans the full frame, checks both sides of wide images and searches closer to the last confirmed position when needed. It uses bilinear sampling and adjusts position smoothing to the amount of movement. The crop follows the midpoint between the temples with a small shift toward the nose in profile. Their 3D separation sets the zoom, and the bottom edge leaves room for the jaw to move. Segmentation selects face skin and hair. A second cut follows the landmarks along the jaw, leaving up to three extra rows of skin under the center of the chin. The projection uses those samples and extends the lower contour without moving the eyes or lips. A frame requires a fresh, unambiguous detection. A short history of coordinates helps reacquire the face after a miss.

Each camera or decoder worker fits a 468-vertex, 898-triangle face to the transparent head. The live X, Y and relative Z landmarks drive the geometry. The mesh normalizes ear-to-ear width using landmarks 234 and 454. The forehead, outer eye corners and nose bridge set pitch independently of the moving jaw. The canonical mesh stabilizes estimated depth. Current image coordinates provide UVs for the webcam texture. Cheek pixels sample slightly inward to reduce edge streaks. Two low-poly ear surfaces follow the temples, with texture coordinates derived from the visible cutout and camera roll. The depth buffer hides the far ear. Alpha masks prevent a clipped ear from punching a hole in the cheek.

The capture worker writes the cutout and its alpha mask in horizontally mirrored order. Local projection and VP8 encoding share that cutout, so the face, head turns and sideways tilts have the same mirror orientation for everyone. The farmer's movement, sprite artwork and saved offsets keep their original game coordinates.

Each projector extracts yaw, pitch and roll from the upper face. It filters small fluctuations and estimates the same angles from decoded video on other clients, without any additional network data. The head turns relative to the farmer. The portrait, pixel hair, hat and split mask layers lean around one animated neck pivot. A nod rotates the 3D surface in front and becomes a neck rotation in profile. From behind, turns and sideways leans follow the player one-to-one. Turning right reveals the right-facing profile. The mapping eases in as the body turns away. In profile, a sideways lean changes viewing elevation. The camera projection and sprite renderer use the same facing-relative head axis. The hair and hat track the projected forehead using the saved fit for the combined viewing angle. Above the temples, live coverage determines the edge of the forehead with no synthetic skin cap.

During an upward look the tracker can retry on a tighter square around the ears. A detector-confirmed fast turn also allows this retry for up to 120 ms. Landmark-only updates cannot extend that window. Each retry needs a current high-confidence landmark fit with compatible geometry, width, position and pitch. A gap of 450 ms without a confirmed fit clears the search region. Multiple faces cancel the retry. Every transmitted image still needs its own segmentation. After a tracking gap, the renderer aligns the held and live images around the brow, then blends the texture and pose over 85–180 ms. It releases the old view at the end of the transition.

For a side-on camera view, the canonical mesh pairs each landmark with its opposite. As the far temple, eye and cheek become hidden, the renderer blends in mirrored geometry and colour from the visible side of the current cutout. This is an approximation, especially for asymmetric features. No face archive or calibration photos are created. An untrackable pose holds the last complete frame and its orientation.

The mesh follows the masked webcam image beyond the forehead and temples. It traces the connected cutout at 17 points along the upper edge of the face, then wraps the visible hair around the head using estimated depth. The projected views include 18 extra rows for hair and 20 below the original projection for jaw motion. The neck pivot and saved fit coordinates stay the same. Keep the top of your hair in the camera frame. The camera cannot capture hair that falls below the jaw.

The worker rasterizes 37 textured views in four groups with separate depth buffers between −117° and +117° with back-face culling, depth testing and bilinear sampling. Each farmer has a separate turn timeline. The game interpolates neighboring views over 195 ms per quarter turn, caps a half turn at 315 ms, and retargets from the current angle on reversal. Beyond profile, the rear sprite progressively covers the ear, cheek and nose as the mesh turns away. The rear head excludes the first row of the shoulders, which stays at body scale. In the 120×140 composite a one-texel black outline follows the live mesh, with a rounded shaded backing where the temples, jaw and neck meet the hair and collar. Only the rear of the head uses a skin sprite. The farmer's pixel hair sits over the webcam hair. Its 16 directions preserve distinct left artwork or mirror the right tile as needed. The nape transitions continuously from its side height to its rear height. At the rear, only pixel art is visible. Only the masked head is encoded. The unmasked preview is local to the active menu tab. It never enters a Frame, encoder, network message or save file. The FaceCam tab shows the viewer count and indicates when tracking is holding the last frame.

The **FaceCam** page shows the local mirrored raw camera on the left and the current fitted mesh on the right. A separate farmer preview uses the same rendering and equipment as the world character. **Video scale**, **Hair scale** and **Hat scale** range from 50% to 150%. **Hat height** and **Hair height** range from −60 to +60 pixels, with positive values raising the layer. Drag a slider, use minus and plus, or right-click to reset. The five settings persist in config.json. Camera consent never persists. Previous fit.json calibration remains read-only. Incoming video is always enabled for eligible players on your map.

Each farmer's shading follows the median colour of the two visible cheeks in their own projected views. A separate estimate for each side follows uneven lighting. Temporal smoothing reduces flicker. The projected face stays intact inside the outline. No colour samples are saved or transmitted separately, and the farmer's saved appearance is unchanged.

The video is submitted after the body and shirt dye and before the hair draw, with the game's under-hair accessory depth. Arms, held items and the environment retain their usual layer ordering.

### 3D straw hat and swept hair

The Straw Hat (item 4) and swept hair (hairstyle 0) each have 256 cel-shaded poses. Run `node tools/render-straw-hat.mjs` in this folder to build both models, transparent 256×256 PNGs in `assets` and enlarged previews in `dist`. Node is only required to regenerate the art.

Each model has a front and a back sheet. A depth buffer separates the visible surfaces along a plane through the tilted head. The renderer submits the rear brim, rear hair, face, fringe and front brim in that order. This lets hair fill the opening from below while the near brim can cover the eyes during a nod. The swept hair has 386 triangles. Large wedge-shaped locks and a stepped nape carry three flat shades, including the outline, multiplied by the farmer’s current tint. Hair and hat share one angle and inclination cell. Each atlas carries 37 local vertical offsets measured at the projected eye corners, with more weight on the nearer eye. On load, the game measures the lower edge of the fringe in each tile. It compensates for that edge as the view changes, keeping the eye-to-hairline distance consistent before the saved fitting offsets are applied. These measurements never go on the wire. The combined PNGs show the full models for inspection.

Columns advance clockwise by 22.5° starting at the front. Rows vary camera elevation after the turn, from 32° up through level at zero-based row 7 to 32° down. The upward range is 0.56 radians and the downward range is 0.38 radians. Nearest-view selection wraps horizontally and clamps vertically. Both pieces share one tile and transform, including saved offsets and roll. Each model falls back independently to the regular renderer if either half is unavailable.

### Other hats and hair

The renderer builds 16 directions for other hairstyles and hats from each item's four original views. It matches colors and edges along rows and columns, then moves the matched features through three intermediate views per quarter turn. The layers share an angle and blend linearly between adjacent views. Their fitted offsets and front-to-side hat width change in proportion to the turn. Each farmer has a reusable 16×32 hair texture and 20×20 hat texture. Mixing premultiplied pixels before drawing keeps overlapping parts opaque. At the four cardinal angles the game draws the original art directly. The renderer keeps the original tint, split mask slices and depth. The hat stays at the front-view height throughout each turn, including the rear view. The head, hair and hat use the same neck anchor and base multiplier of 2.5, so they move together during walking and tool animations. No hat is added to the video stream.

A detection miss holds the last good turn in memory. An explicit SMAPI presence flag lets existing viewers retain their last frame without repeating VP8 packets. A new keyframe resumes the feed. Camera stop, map exit, disconnect and presence timeout still clear the face.

The host derives the Steam roster from Stardew's authenticated connections. SMAPI carries the roster and presence. Steam Networking Messages channel 0x4643 carries media. Send and receive decisions require both matching map names and membership in the current farmer collection. Random stream and location tokens reject stale messages. All texture work stays on the game thread. Harmony patches only the two relevant farmer drawing methods. It checks the expected call layout before applying either patch.

## Checks included

- Fake camera and access-denied sources, blank scene, real model inference on a public test fixture, ambiguous face rejection, jawline alignment, background and neck removal, hidden-color scrubbing, malformed payloads, memory and processing measurements.
- Synthetic mesh tests check both ear textures, far-ear occlusion, masked ears, near-side visibility, UV mapping, changes in nose depth, camera pose compensation and invalid geometry.
- A 30-frame 640×360 fixture with changing face size and position, off-centre acquisition, an empty frame after tracking, and a second face outside the tracked region.
- Simulated two- and four-player routing, opt-out, map exit, reconnect, expiry and receive-only behavior. Synthetic moving pixels cross the native encoder, managed envelope, bounded decode workers and native decoder with an intentional loss.
- Actual Harmony patch registration against the isolated game assembly, all 16 turn combinations, rear occlusion and nape width, cheek sampling, lighting changes, four directions across all 126 frame offsets, hat alignment including split masks and native DLL loading from the extracted ZIP. The test runner resolves SMAPI's bundled MonoMod dependency locally.

## Live qualification still needed

1. Start an online Steam farm with two clients on different platforms, then repeat with four. Start with cameras off, verify one-way viewing, then simultaneous sharing. Check the head, quick turns, mid-turn reversals, player identity and audience count. Include an unmodded guest.
2. Test each direction at different zooms while walking, fishing, hoeing, fighting and riding. Try both body types, different hair, accessories, hats and dyed clothing. Confirm normal tools and depth behind trees. Walk into bed and check the live head, hair and hat above the blanket during the sleep prompt, while resting and after getting up. Check menus, swimming, the pass-out animation and portraits for original art.
3. Walk out of frame, invite a second person into frame, deny camera access, disconnect a device and turn Camera off on the FaceCam tab. Check that the background and neck are removed and that leaving the session stops capture. Verify the face freezes through tracking loss, resumes on reacquisition and clears when Camera is unchecked.
4. Move one player indoors, reconnect and change farms. Verify no cross-map video or stale frames. Test unavailable Steam routes and a peer disconnect during capture.
5. Measure delivered frame rate, end-to-end latency, Steam traffic, process memory and gameplay frame times on each client. Local harness measurements cover processing and in-process delivery only.
