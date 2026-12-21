#Requires -Version 7.3
[CmdletBinding()]
param([string]$GamePath, [switch]$Offline, [string]$VerificationRoot, [string]$WorkRoot)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = $PSScriptRoot
$work = if ($WorkRoot) { [IO.Path]::GetFullPath($WorkRoot) } else { Join-Path $root '.build' }
$refs = Join-Path $work 'refs'
$cache = Join-Path $work 'cache'
$dist = Join-Path $root 'dist'
$native = Join-Path $work 'windows-integrated'
$engine = Join-Path $work 'engine-sources'
$py = if ($env:FACECAM_PYTHON) { $env:FACECAM_PYTHON } else { 'python' }
$version = (Get-Content -Raw -LiteralPath "$root\mod\manifest.json" | ConvertFrom-Json).Version
$dist = Join-Path $dist $version
$env:DOTNET_CLI_HOME = $work
$env:NUGET_PACKAGES = Join-Path $work 'packages'
$env:DOTNET_NOLOGO = '1'
New-Item -ItemType Directory -Force -Path $refs,$cache,$dist | Out-Null

function Get-VerifiedDependency([string]$Name, [string]$Hash, [string]$Uri) {
    $path = Join-Path $cache $Name
    if (!(Test-Path -LiteralPath $path)) {
        if ($Offline) { throw "Missing cached dependency $Name" }
        curl.exe -fsSL --retry 3 --proto '=https' --proto-redir '=https' $Uri -o $path
    }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $Hash) {
        throw "SHA-256 mismatch for $Name"
    }
}

Get-VerifiedDependency 'smapi.zip' 'DD01DDCA7B566BFE0D3B3D2D03833496ABC56C53DA976241F2AB443F5484ACC4' 'https://github.com/Pathoschild/SMAPI/releases/download/4.5.2/SMAPI-4.5.2-installer.zip'
Get-VerifiedDependency 'vpx.tar.gz' '1020F184046187BAA2985DBDE38E0691F49C44088BCA7A1842B0236C6081DC0A' 'https://github.com/webmproject/libvpx/archive/refs/tags/v1.17.0.tar.gz'
Get-VerifiedDependency 'face.tflite' 'B4578F35940BF5A1A655214A1CCE5CAB13EBA73C1297CD78E1A04C2380B0152F' 'https://storage.googleapis.com/mediapipe-models/face_detector/blaze_face_short_range/float16/1/blaze_face_short_range.tflite'
Get-VerifiedDependency 'face_landmark.tflite' '1055CB9D4A9CA8B8C688902A3A5194311138BA256BCC94E336D8373A5F30C814' 'https://storage.googleapis.com/mediapipe-assets/face_landmark.tflite'
Get-VerifiedDependency 'selfie.tflite' 'C6748B1253A99067EF71F7E26CA71096CD449BAEFA8F101900EA23016507E0E0' 'https://storage.googleapis.com/mediapipe-models/image_segmenter/selfie_multiclass_256x256/float32/1/selfie_multiclass_256x256.tflite'
Get-VerifiedDependency 'canonical_face_model.obj' '8BAC80443397E113F41A8B565EA72C59390BC031D9DEFAB289DBA7BC0C54E618' 'https://raw.githubusercontent.com/google-ai-edge/mediapipe/v0.10.21/mediapipe/modules/face_geometry/data/canonical_face_model.obj'
Get-VerifiedDependency 'model-LICENSE.txt' '8707EEF0533987EFC5B155D64761EEB6E20793F50B9BD1A68DAD1CF4719D0ED8' 'https://raw.githubusercontent.com/google-ai-edge/mediapipe/master/LICENSE'
Get-VerifiedDependency 'portrait.jpg' 'A6F11EFAA834706DB23F275B6115058FA87FC7F14362681E6ABE14E82749DE3E' 'https://storage.googleapis.com/mediapipe-assets/portrait.jpg'

# Nothing is written under GamePath, including when run from the game folder.
foreach ($file in 'Stardew Valley.dll','StardewValley.GameData.dll','MonoGame.Framework.dll','xTile.dll','Steamworks.NET.dll') {
    if ($GamePath) { Copy-Item -LiteralPath (Join-Path $GamePath $file) -Destination $refs }
    if (!(Test-Path -LiteralPath "$refs\$file")) { throw "Missing $file. Specify -GamePath for the first build." }
}
if ((Get-Item -LiteralPath "$refs\Stardew Valley.dll").VersionInfo.ProductVersion -notlike '1.6.15,*') {
    throw 'Build with Stardew Valley 1.6.15.'
}
$installer = 'SMAPI 4.5.2 installer/internal/windows/install.dat'
tar.exe -xf "$cache\smapi.zip" -C $work $installer
tar.exe -xf "$work\$installer" -C $refs
tar.exe -xf "$cache\vpx.tar.gz" -C $work
if (!(Get-Command cl.exe -ErrorAction SilentlyContinue)) {
    $vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -version '[17.0,18.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    Import-Module "$vs\Common7\Tools\Microsoft.VisualStudio.DevShell.dll"
    Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64'
}
$arguments = @("$root\tools\build_inference.py",$cache,$engine)
if ($Offline) { $arguments += '--offline' }
& $py @arguments
cmake -S "$root\native" "-DINFERENCE_ROOT=$engine" -B $native -G Ninja -DCMAKE_BUILD_TYPE=Release "-DFETCHCONTENT_SOURCE_DIR_VPX=$work\libvpx-1.17.0"
cmake --build $native --config Release --target media_test FaceCamNative camera_test --parallel 4
& "$native\camera_test.exe"

$tests = Join-Path $root 'tests\FaceCam.Tests.csproj'
if ($Offline) { dotnet restore $tests --source $cache "-p:GamePath=$refs" -p:NuGetAudit=false }
else { dotnet restore $tests --source https://api.nuget.org/v3/index.json "-p:GamePath=$refs" }
dotnet build $tests "-p:GamePath=$refs" -c Release --no-restore -m:1 /p:UseSharedCompilation=false
$bundle = [ordered]@{
    'licenses/Runtime-Notices.txt' = "$root\licenses\Runtime-Notices.txt"
    'licenses/inference-sources.json' = "$root\licenses\inference-sources.json"
    'manifest.json' = "$root\mod\manifest.json"
    'config.json' = "$root\mod\config.json"
    'FaceCam.dll' = "$root\mod\bin\Release\net6.0\FaceCam.dll"
    'LICENSE' = "$root\LICENSE"
    'INSTALL.txt' = "$root\INSTALL.txt"
    'NOTICES.txt' = "$root\NOTICES.txt"
    'assets/FaceCamNative.dll' = "$native\FaceCamNative.dll"
    'assets/straw-hat.png' = "$root\assets\straw-hat.png"
    'assets/straw-hat-back.png' = "$root\assets\straw-hat-back.png"
    'assets/straw-hat-front.png' = "$root\assets\straw-hat-front.png"
    'assets/swept-hair.png' = "$root\assets\swept-hair.png"
    'assets/swept-hair-back.png' = "$root\assets\swept-hair-back.png"
    'assets/swept-hair-front.png' = "$root\assets\swept-hair-front.png"
    'assets/face.tflite' = "$cache\face.tflite"
    'assets/face_landmark.tflite' = "$cache\face_landmark.tflite"
    'assets/selfie.tflite' = "$cache\selfie.tflite"
    'assets/canonical_face_model.obj' = "$cache\canonical_face_model.obj"
    'licenses/model-LICENSE.txt' = "$cache\model-LICENSE.txt"
    'licenses/libvpx-LICENSE.txt' = "$work\libvpx-1.17.0\LICENSE"
    'licenses/libvpx-PATENTS.txt' = "$work\libvpx-1.17.0\PATENTS"
    'licenses/stb-LICENSE.txt' = "$root\licenses\stb-LICENSE.txt"
}
if (!$VerificationRoot) { $VerificationRoot = $work }
$run = Join-Path $VerificationRoot ("verify-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$zip = Join-Path $run 'StardewFaceCam-Windows-x64.zip'
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $bundle.GetEnumerator()) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.Value, "FarmerFaceCam/$($file.Key)") | Out-Null
    }
} finally { $archive.Dispose() }

[IO.Compression.ZipFile]::ExtractToDirectory($zip, "$run\unpacked")
$extracted = Join-Path $run 'unpacked\FarmerFaceCam'
foreach ($file in $bundle.GetEnumerator()) {
    if ((Get-FileHash -LiteralPath "$extracted\$($file.Key)").Hash -ne (Get-FileHash -LiteralPath $file.Value).Hash) {
        throw "Archive integrity failure for $($file.Key)"
    }
}
& "$native\media_test.exe" "$extracted\assets" "$cache\portrait.jpg" "$run\synthetic.bin"
& "$root\tests\bin\Release\net6.0\win-x64\FaceCam.Tests.exe" "$extracted\assets" "$run\synthetic.bin"
Copy-Item -LiteralPath $zip -Destination $dist -Force
Get-FileHash -LiteralPath "$dist\StardewFaceCam-Windows-x64.zip" | Format-List Path,Hash
