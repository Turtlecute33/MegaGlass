# SPDX-License-Identifier: GPL-3.0-only
#
# Builds MegaGlass for Windows into dist\win-x64: the native engine (build-native.ps1, which
# runs bootstrap.ps1 and build-deps.ps1 first) and the app, self-contained (no .NET or Windows
# App SDK install needed on the PC that runs it). The app is compiled ahead of time to native
# code (Native AOT): it starts fast and needs no JIT.
#
#   .\scripts\build-app.ps1              # build into dist\win-x64
#   .\scripts\build-app.ps1 -Zip         # and package dist\MegaGlass-windows-<version>.zip
#   .\scripts\build-app.ps1 -Run         # and start it
#   .\scripts\build-app.ps1 -SkipNative  # use the MegaGlass.Native.dll already in build\native
#   .\scripts\build-app.ps1 -NoAot       # JIT build with ReadyToRun code instead of Native AOT
#
# Requires the .NET 10 SDK and Visual Studio 2022 (Build Tools are enough) with the C++ workload.

[CmdletBinding()]
param(
    [switch]$Zip,
    [switch]$Run,
    [switch]$SkipNative,
    [switch]$NoAot,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root "src\MegaGlass\MegaGlass.csproj"
$output = Join-Path $root "dist\win-x64"

if (-not $SkipNative) { & (Join-Path $PSScriptRoot "build-native.ps1") }
$native = Join-Path $root "build\native\MegaGlass.Native.dll"
if (-not (Test-Path $native)) { throw "build\native\MegaGlass.Native.dll is missing. Run without -SkipNative." }

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "dotnet was not found. Install the .NET 10 SDK: https://dotnet.microsoft.com/download"
}
# The AOT compiler links with the MSVC linker, which it finds with vswhere (not on PATH).
$installer = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer"
if ((Test-Path (Join-Path $installer "vswhere.exe")) -and ($env:PATH -notlike "*$installer*")) {
    $env:PATH = "$env:PATH;$installer"
}

Get-Process MegaGlass -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$output*" } | Stop-Process -Force
Remove-Item $output -Recurse -Force -ErrorAction SilentlyContinue
$mode = if ($NoAot) { "-p:PublishReadyToRun=true" } else { "-p:PublishAot=true" }
Write-Host "Publishing $Configuration ($mode) to $output" -ForegroundColor Cyan
dotnet publish $project -c $Configuration -r win-x64 -o $output --nologo $mode
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# Debug symbols are not part of the app.
Get-ChildItem $output -Filter *.pdb | Remove-Item
$exe = Join-Path $output "MegaGlass.exe"
$sizeMb = [math]::Round(((Get-ChildItem $output -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
Write-Host "Built $exe ($sizeMb MB with the runtime)" -ForegroundColor Green

if ($Zip) {
    $version = (Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0]
    $archive = Join-Path $root "dist\MegaGlass-windows-$version.zip"
    Remove-Item $archive -ErrorAction SilentlyContinue
    Compress-Archive -Path (Join-Path $output "*") -DestinationPath $archive
    $hash = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Packaged $archive" -ForegroundColor Green
    Write-Host "SHA-256 $hash"
}

if ($Run) { Start-Process $exe }
