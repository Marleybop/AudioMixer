<#
.SYNOPSIS
  Builds AudioMixer's native noise cancelling (native/denoise) from source.

.DESCRIPTION
  Checks out DeepFilterNet at a pinned release, builds the panic-safe wrapper in native/denoise as a DLL and copies it,
  with the DeepFilterNet 3 model, to native/bin. The app picks them up from there at build time; without them it runs
  with noise cancelling shown as unavailable. Needs Rust (rustup) and the Visual Studio C++ build tools.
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
Get-ChildItem $out | Select-Object Name, Length
