# SPDX-License-Identifier: GPL-3.0-only
#
# Builds MegaGlass for Windows into dist\win-x64: the native engine (build-native.ps1, which
# runs bootstrap.ps1 and build-deps.ps1 first) and the app, self-contained (no .NET or Windows
# App SDK install needed on the PC that runs it). The app is compiled ahead of time to native
# code (Native AOT): it starts fast and needs no JIT.
#
#   .\scripts\build-app.ps1              # build into dist\win-x64
#   .\scripts\build-app.ps1 -Exe         # and pack it into dist\MegaGlass-windows-<version>.exe (the portable release)
#   .\scripts\build-app.ps1 -Setup       # and build the installer dist\MegaGlass-windows-<version>-setup.exe
#   .\scripts\build-app.ps1 -Zip         # and package dist\MegaGlass-windows-<version>.zip
#   .\scripts\build-app.ps1 -Run         # and start it
#   .\scripts\build-app.ps1 -SkipNative  # use the MegaGlass.Native.dll already in build\native
#   .\scripts\build-app.ps1 -NoAot       # JIT build with ReadyToRun code instead of Native AOT
#
# Requires the .NET 10 SDK and Visual Studio 2022 (Build Tools are enough) with the C++ workload;
# -Setup also Inno Setup 6 (winget install JRSoftware.InnoSetup).

[CmdletBinding()]
param(
    [switch]$Exe,
    [switch]$Setup,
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
$appExe = Join-Path $output "MegaGlass.exe"
$sizeMb = [math]::Round(((Get-ChildItem $output -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
Write-Host "Built $appExe ($sizeMb MB with the runtime)" -ForegroundColor Green
$version = (Get-Item $appExe).VersionInfo.ProductVersion.Split('+')[0]

if ($Exe) {
    # One exe for the release: the launcher (src\MegaGlass.Launcher) carries the app folder,
    # zipped, and unpacks it once into %LOCALAPPDATA%\Programs\MegaGlass.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $payload = Join-Path $root "build\payload.zip"
    New-Item -ItemType Directory -Force (Split-Path $payload) | Out-Null
    Remove-Item $payload -ErrorAction SilentlyContinue
    [IO.Compression.ZipFile]::CreateFromDirectory($output, $payload, [IO.Compression.CompressionLevel]::Optimal, $false)
    $payloadHash = (Get-FileHash $payload -Algorithm SHA256).Hash.ToLowerInvariant()
    $launcher = Join-Path $root "build\launcher"
    Remove-Item $launcher -Recurse -Force -ErrorAction SilentlyContinue
    dotnet publish (Join-Path $root "src\MegaGlass.Launcher\MegaGlass.Launcher.csproj") -c $Configuration -r win-x64 -o $launcher `
        --nologo "-p:PayloadZip=$payload" "-p:PayloadHash=$payloadHash" "-p:Version=$version"
    if ($LASTEXITCODE -ne 0) { throw "The launcher did not build (exit code $LASTEXITCODE)" }
    $release = Join-Path $root "dist\MegaGlass-windows-$version.exe"
    Copy-Item (Join-Path $launcher "MegaGlass.exe") $release -Force
    $exeMb = [math]::Round((Get-Item $release).Length / 1MB, 1)
    Write-Host "Packed $release ($exeMb MB)" -ForegroundColor Green
    Write-Host "SHA-256 $((Get-FileHash $release -Algorithm SHA256).Hash.ToLowerInvariant())"
}

if ($Setup) {
    # The installer (installer\MegaGlass.iss). Inno Setup's compiler is on PATH or where its
    # installer puts it, for this user or for all users.
    $iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
    if (-not $iscc) {
        $iscc = @("$env:LOCALAPPDATA\Programs", ${env:ProgramFiles(x86)}, $env:ProgramFiles) |
            ForEach-Object { Join-Path $_ "Inno Setup 6\ISCC.exe" } | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $iscc) { throw "Inno Setup 6 was not found. Install it: winget install JRSoftware.InnoSetup" }
    & $iscc /Q "/DSourceDir=$output" "/DOutputDir=$(Join-Path $root 'dist')" "/DAppVersion=$version" (Join-Path $root "installer\MegaGlass.iss")
    if ($LASTEXITCODE -ne 0) { throw "The installer did not build (exit code $LASTEXITCODE)" }
    $setupExe = Join-Path $root "dist\MegaGlass-windows-$version-setup.exe"
    $setupMb = [math]::Round((Get-Item $setupExe).Length / 1MB, 1)
    Write-Host "Built $setupExe ($setupMb MB)" -ForegroundColor Green
    Write-Host "SHA-256 $((Get-FileHash $setupExe -Algorithm SHA256).Hash.ToLowerInvariant())"
}

if ($Zip) {
    $archive = Join-Path $root "dist\MegaGlass-windows-$version.zip"
    Remove-Item $archive -ErrorAction SilentlyContinue
    Compress-Archive -Path (Join-Path $output "*") -DestinationPath $archive
    $hash = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Packaged $archive" -ForegroundColor Green
    Write-Host "SHA-256 $hash"
}

if ($Run) { Start-Process $appExe }
