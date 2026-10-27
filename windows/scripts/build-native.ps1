# SPDX-License-Identifier: GPL-3.0-only
#
# Builds MegaGlass.Native.dll (the MEGA SDK and the C interface of native/include/megaglass.h)
# into build\native, with the MSVC of Visual Studio 2022 or its Build Tools, CMake and Ninja.
# Runs bootstrap.ps1 and build-deps.ps1 first; they do nothing when Vendor is up to date.

[CmdletBinding()]
param(
    [ValidateSet("Release", "RelWithDebInfo", "Debug")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent

& (Join-Path $PSScriptRoot "bootstrap.ps1")
& (Join-Path $PSScriptRoot "build-deps.ps1")

# The x64 compiler environment of the newest Visual Studio with the C++ tools.
$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "Visual Studio 2022 (or its Build Tools) with the C++ workload is required." }
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw "Visual Studio has no C++ x64 tools. Add the 'Desktop development with C++' workload." }
# vcvars64.bat and the .NET AOT compiler find Visual Studio with vswhere, which is not on PATH.
$installer = Split-Path $vswhere -Parent
if ($env:PATH -notlike "*$installer*") { $env:PATH = "$env:PATH;$installer" }
if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
    $vcvars = Join-Path $vs "VC\Auxiliary\Build\vcvars64.bat"
    cmd /c "`"$vcvars`" >nul && set" | ForEach-Object {
        $i = $_.IndexOf("=")
        if ($i -gt 0) { [Environment]::SetEnvironmentVariable($_.Substring(0, $i), $_.Substring($i + 1), "Process") }
    }
}
$cmake = (Get-Command cmake.exe -ErrorAction SilentlyContinue).Source
if (-not $cmake) { $cmake = Join-Path $vs "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe" }
$ninja = (Get-Command ninja.exe -ErrorAction SilentlyContinue).Source
if (-not $ninja) { $ninja = Join-Path $vs "Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe" }

# CMake and the compiler write warnings to stderr: in Windows PowerShell they must not stop the
# script. The exit codes say whether a step failed.
$ErrorActionPreference = "Continue"
$build = Join-Path $root "build\native"
$vcpkg = Join-Path $root "Vendor\vcpkg"
& $cmake -S (Join-Path $root "native") -B $build -G Ninja `
    "-DCMAKE_MAKE_PROGRAM=$ninja" `
    "-DCMAKE_BUILD_TYPE=$Configuration" `
    "-DCMAKE_TOOLCHAIN_FILE=$vcpkg\scripts\buildsystems\vcpkg.cmake" `
    "-DVCPKG_TARGET_TRIPLET=x64-windows-megaglass" `
    "-DVCPKG_OVERLAY_TRIPLETS=$root\scripts\triplets" `
    "-DVCPKG_INSTALLED_DIR=$vcpkg\installed" `
    "-DVCPKG_MANIFEST_MODE=OFF" `
    "-DCMAKE_POLICY_DEFAULT_CMP0091=NEW"
if ($LASTEXITCODE -ne 0) { throw "CMake configure failed" }
& $cmake --build $build --target MegaGlass.Native
if ($LASTEXITCODE -ne 0) { throw "Native build failed" }

$dll = Join-Path $build "MegaGlass.Native.dll"
$sizeMb = [math]::Round((Get-Item $dll).Length / 1MB, 1)
Write-Host "Built $dll ($sizeMb MB)" -ForegroundColor Green
