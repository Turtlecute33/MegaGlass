# SPDX-License-Identifier: GPL-3.0-only
#
# Builds the SDK dependencies from source with vcpkg, pinned to the baseline that the MEGA SDK
# uses. Overlay ports, the first one that has a port wins:
#  - scripts/ports: curl, OpenSSL, libsodium and zlib with security updates (see its README).
#  - the MEGA SDK ports: Crypto++ 8.9 with MEGA's patch, and ICU 74.2 with MEGA's data filter.
# Does nothing when Vendor/vcpkg/installed was built from the same pins. The native CMake build
# (scripts/build-native.ps1) uses that tree through the vcpkg toolchain file.
#
# Requires Visual Studio 2022 (Build Tools are enough) with the C++ workload, and git.

[CmdletBinding()]
param([switch]$Force)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$vendor = Join-Path $root "Vendor"
$sdkDir = Join-Path $vendor "mega-sdk"
$vcpkgDir = Join-Path $vendor "vcpkg"
$triplet = "x64-windows-megaglass"
# The triplet turns off the non-HTTP protocols of curl. curl uses OpenSSL for TLS, as on macOS.
# The SDK authenticates the MEGA API by its pinned public key (CURLOPT_PINNEDPUBLICKEY); transfer
# connections carry end-to-end encrypted data and are not certificate-checked.
# SQLite is not a vcpkg package: native/CMakeLists.txt builds SQLite3 Multiple Ciphers (Vendor/sqlite3mc).
$packages = @("cryptopp", "curl[core,openssl,websockets,zstd]", "icu", "libsodium", "libuv", "openssl")

$env:VCPKG_DISABLE_METRICS = "1"
# Sources and tools that vcpkg downloads stay inside Vendor, not in the user profile.
$env:VCPKG_DOWNLOADS = Join-Path $vendor "vcpkg-downloads"

if (-not (Test-Path (Join-Path $sdkDir "vcpkg.json"))) { throw "Run scripts\bootstrap.ps1 first." }
$baseline = (Get-Content (Join-Path $sdkDir "vcpkg.json") -Raw | ConvertFrom-Json).'builtin-baseline'

# A hash of everything that selects what gets built.
function Get-Pins {
    $files = @(Get-Item (Join-Path $root "scripts\build-deps.ps1"))
    foreach ($dir in "scripts\ports", "scripts\triplets", "Vendor\mega-sdk\cmake\vcpkg_overlay_ports") {
        # Documentation does not select what gets built.
        $files += Get-ChildItem (Join-Path $root $dir) -Recurse -File | Where-Object { $_.Extension -ne ".md" }
    }
    $lines = $files | Sort-Object { $_.FullName.Substring($root.Length).Replace('\', '/') } -Culture ([cultureinfo]::InvariantCulture) | ForEach-Object {
        "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash) $($_.FullName.Substring($root.Length + 1).Replace('\', '/'))"
    }
    $text = "$baseline`n" + ($lines -join "`n")
    $sha = [System.Security.Cryptography.SHA256]::Create()
    -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text)) | ForEach-Object { $_.ToString("x2") })
}

$pins = Get-Pins
$installed = Join-Path $vcpkgDir "installed"
$pinsFile = Join-Path $installed "$triplet\PINS"
if (-not $Force -and (Test-Path $pinsFile) -and ((Get-Content $pinsFile -Raw).Trim() -eq $pins)) {
    Write-Host "Dependencies up to date in $installed"
    exit 0
}

if (-not (Test-Path (Join-Path $vcpkgDir ".git"))) {
    git init -q $vcpkgDir
    git -C $vcpkgDir remote add origin https://github.com/microsoft/vcpkg.git
}
$head = git -C $vcpkgDir rev-parse -q --verify HEAD 2>$null
if ($head -ne $baseline) {
    Write-Host "Fetching vcpkg $($baseline.Substring(0, 10))"
    git -C $vcpkgDir fetch -q --depth 1 origin $baseline
    if ($LASTEXITCODE -ne 0) { throw "git fetch of vcpkg failed" }
    git -C $vcpkgDir checkout -q -f FETCH_HEAD
    Remove-Item (Join-Path $vcpkgDir "vcpkg.exe") -ErrorAction SilentlyContinue
}
$vcpkg = Join-Path $vcpkgDir "vcpkg.exe"
if (-not (Test-Path $vcpkg)) {
    & (Join-Path $vcpkgDir "bootstrap-vcpkg.bat") -disableMetrics
    if ($LASTEXITCODE -ne 0) { throw "bootstrap-vcpkg failed" }
}
# The vcpkg scripts and the ports that the overlays do not replace come from this tree: a local
# edit there must not ship.
$edits = git -C $vcpkgDir status --porcelain -- .
if ($edits) {
    Write-Host $edits
    throw "Vendor\vcpkg has local edits. To discard them: git -C Vendor\vcpkg checkout -f HEAD -- . ; git -C Vendor\vcpkg clean -fd"
}

# vcpkg does not rebuild a port that is already installed, so start from an empty tree.
# Unchanged packages come back from the vcpkg binary cache.
Remove-Item $installed -Recurse -Force -ErrorAction SilentlyContinue
& $vcpkg install --classic `
    --triplet $triplet `
    --overlay-ports (Join-Path $root "scripts\ports") `
    --overlay-ports (Join-Path $sdkDir "cmake\vcpkg_overlay_ports") `
    --overlay-triplets (Join-Path $root "scripts\triplets") `
    --x-install-root $installed `
    --clean-after-build `
    @packages
if ($LASTEXITCODE -ne 0) { throw "vcpkg install failed" }

# Each port in scripts/ports must be the installed version.
$status = Get-Content (Join-Path $installed "vcpkg\status") -Raw
$versions = @{}
foreach ($paragraph in $status -split "\r?\n\r?\n") {
    $fields = @{}
    foreach ($line in $paragraph -split "\r?\n") {
        $i = $line.IndexOf(": ")
        if ($i -gt 0) { $fields[$line.Substring(0, $i)] = $line.Substring($i + 2) }
    }
    if ($fields["Architecture"] -eq $triplet -and $fields["Version"] -and -not $fields["Feature"]) {
        $port = if ($fields["Port-Version"]) { $fields["Port-Version"] } else { "0" }
        $versions[$fields["Package"]] = "$($fields["Version"])#$port"
    }
}
foreach ($manifest in Get-ChildItem (Join-Path $root "scripts\ports\*\vcpkg.json")) {
    $port = Get-Content $manifest.FullName -Raw | ConvertFrom-Json
    $portVersion = if ($port.'port-version') { $port.'port-version' } else { 0 }
    $expected = "$($port.version)#$portVersion"
    if ($versions[$port.name] -ne $expected) {
        throw "$($port.name) $($versions[$port.name]) is installed, not $expected from scripts/ports"
    }
}

Set-Content -Path $pinsFile -Value $pins -NoNewline -Encoding ascii

Write-Host "Dependencies ready in ${installed}\${triplet}:" -ForegroundColor Green
Get-ChildItem (Join-Path $installed "$triplet\lib") -Filter *.lib | ForEach-Object { "  $($_.Name)" }
