<#
.SYNOPSIS
  Builds AudioMixer's native noise cancelling (native/denoise) from source.

.DESCRIPTION
  Checks out DeepFilterNet at a pinned release, builds the panic-safe wrapper in native/denoise as a DLL and copies it,
  with the DeepFilterNet 3 model, to native/bin. Then fetches Valve's Steam Audio release (spatial audio), checks it
  against its pinned SHA-256 and Valve's signature, and copies its Windows DLL there too. The app picks them up from there at build time; without them it runs
  with noise cancelling and spatial audio shown as unavailable. Needs Rust (rustup) and the Visual Studio C++ build tools.
#>
$ErrorActionPreference = 'Stop'
$DeepFilterNetTag = 'v0.5.6'
$DeepFilterNetCommit = '978576aa8400552a4ce9730838c635aa30db5e61'

$root = Split-Path $PSScriptRoot -Parent
$crate = Join-Path $root 'native\denoise'
$deps = Join-Path $crate '.deps'
$source = Join-Path $deps 'DeepFilterNet'
$out = Join-Path $root 'native\bin'

if (-not (Get-Command cargo -ErrorAction SilentlyContinue)) {
    $env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"
}

if (-not (Test-Path $source)) {
    New-Item -ItemType Directory -Force $deps | Out-Null
    git clone --quiet --depth 1 --branch $DeepFilterNetTag https://github.com/Rikorose/DeepFilterNet.git $source
}
$commit = git -C $source rev-parse HEAD
if ($commit -ne $DeepFilterNetCommit) {
    throw "DeepFilterNet checkout is at $commit, expected $DeepFilterNetCommit ($DeepFilterNetTag). Delete $source and run again."
}

cargo build --release --manifest-path (Join-Path $crate 'Cargo.toml')
if ($LASTEXITCODE -ne 0) { throw 'cargo build failed' }

New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item (Join-Path $crate 'target\release\audiomixer_denoise.dll') $out -Force
Copy-Item (Join-Path $source 'models\DeepFilterNet3_onnx.tar.gz') $out -Force

# ---- Steam Audio (spatial audio): Valve's signed release, pinned by hash; only its Windows DLL is used ----
$SteamAudioVersion = '4.8.1'
$SteamAudioSha256 = '4A0AA5EC1176F38F0B0993A37C2259D9E86F27E22D5E24F83EC4C3CB9A1D5449'
$steamZip = Join-Path $deps "steamaudio_$SteamAudioVersion.zip"
if (-not (Test-Path $steamZip)) {
    Invoke-WebRequest "https://github.com/ValveSoftware/steam-audio/releases/download/v$SteamAudioVersion/steamaudio_$SteamAudioVersion.zip" -OutFile $steamZip
}
if ((Get-FileHash $steamZip -Algorithm SHA256).Hash -ne $SteamAudioSha256) {
    Remove-Item $steamZip
    throw "Steam Audio download doesn't match its pinned SHA-256; deleted it."
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($steamZip)
try {
    $entry = $zip.GetEntry('steamaudio/lib/windows-x64/phonon.dll')
    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $out 'phonon.dll'), $true)
    # Steam Audio's own third-party licences (Intel IPP, FFTS, PFFFT, MySOFA, Embree) travel with the DLL.
    $notices = $zip.GetEntry('steamaudio/THIRDPARTY.md')
    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($notices, (Join-Path $out 'SteamAudio-THIRDPARTY.md'), $true)
}
finally { $zip.Dispose() }
$signature = Get-AuthenticodeSignature (Join-Path $out 'phonon.dll')
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike 'CN=Valve Corp.*') {
    Remove-Item (Join-Path $out 'phonon.dll')
    throw "phonon.dll isn't validly signed by Valve ($($signature.Status)); deleted it."
}
Get-ChildItem $out | Select-Object Name, Length
