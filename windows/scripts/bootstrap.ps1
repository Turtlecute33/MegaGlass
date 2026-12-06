# SPDX-License-Identifier: GPL-3.0-only
#
# Fetches the MEGA SDK at a pinned commit and applies patches/, and fetches the pinned source of
# SQLite3 Multiple Ciphers.
# The work tree must be the pinned commit with exactly these patches: an old patch or a local
# edit is reset, and the edits go to the git stash of the SDK first.

$ErrorActionPreference = "Stop"
$sdkRepo = "https://github.com/meganz/sdk.git"
$sdkCommit = "7e4519cc1d8c42312444482766b761c899894e6f" # v10.21.0, as MegaGlass for macOS and Android

$root = Split-Path $PSScriptRoot -Parent
$vendor = Join-Path $root "Vendor"
$sdkDir = Join-Path $vendor "mega-sdk"
New-Item -ItemType Directory -Force $vendor | Out-Null

function Invoke-SdkGit { & git -C $sdkDir @args; if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }

if (-not (Test-Path (Join-Path $sdkDir ".git"))) {
    git init -q $sdkDir
    Invoke-SdkGit remote add origin $sdkRepo
}
# The SDK patches and sources have LF line endings: git must not convert them.
Invoke-SdkGit config core.autocrlf false

$head = git -C $sdkDir rev-parse -q --verify HEAD 2>$null
if ($head -ne $sdkCommit) {
    if ($head) {
        git -C $sdkDir stash push -q --include-untracked -m "bootstrap.ps1 $(Get-Date -Format s)"
    }
    Write-Host "Fetching MEGA SDK $($sdkCommit.Substring(0, 10))"
    Invoke-SdkGit fetch -q --depth 1 origin $sdkCommit
    Invoke-SdkGit checkout -q -f FETCH_HEAD
}

$patches = @(Get-ChildItem (Join-Path $root "patches") -Filter "mega-sdk-*.patch" | Sort-Object Name)
$env:GIT_INDEX_FILE = Join-Path $sdkDir ".git\megaglass-index"
try {
    Remove-Item $env:GIT_INDEX_FILE -ErrorAction SilentlyContinue
    Invoke-SdkGit read-tree HEAD
    foreach ($patch in $patches) {
        git -C $sdkDir apply --cached $patch.FullName
        if ($LASTEXITCODE -ne 0) { throw "Patch does not apply: $($patch.Name)" }
    }
    $expected = Invoke-SdkGit write-tree
    Copy-Item (Join-Path $sdkDir ".git\index") $env:GIT_INDEX_FILE -ErrorAction SilentlyContinue
    if (-not (Test-Path $env:GIT_INDEX_FILE)) { Invoke-SdkGit read-tree HEAD }
    Invoke-SdkGit add -A
    $work = Invoke-SdkGit write-tree
} finally {
    Remove-Item $env:GIT_INDEX_FILE -ErrorAction SilentlyContinue
    Remove-Item Env:\GIT_INDEX_FILE
}

if ($work -ne $expected) {
    if ((git -C $sdkDir status --porcelain) -ne $null) {
        git -C $sdkDir stash push -q --include-untracked -m "bootstrap.ps1 $(Get-Date -Format s)"
        Write-Host "Local edits of Vendor\mega-sdk moved to: git -C Vendor\mega-sdk stash list"
    }
    # Without the index, the reset writes every file again (also files that an older checkout
    # wrote with CRLF line endings, which git would take as unchanged).
    Invoke-SdkGit rm -q -r --cached .
    Invoke-SdkGit reset -q --hard
    Invoke-SdkGit clean -q -fd
    foreach ($patch in $patches) { Invoke-SdkGit apply $patch.FullName }
    Write-Host "MEGA SDK reset to $($sdkCommit.Substring(0, 10)) with patches\"
}

# SQLite3 Multiple Ciphers: SQLite with page encryption. The app lock encrypts the SDK databases
# with it. The release file is pinned by its SHA-256; native/CMakeLists.txt builds the one C file.
$mcVersion = "2.7.1"
$mcSqlite = "3.54.1"
$mcSha256 = "d6bc59678e015c5ac6d3ec5d7b657c351230b36c8052b185e446c9d52ba01af0" # as MegaGlass for macOS
$mcDir = Join-Path $vendor "sqlite3mc"
$mcPin = Join-Path $mcDir "PIN"
if (-not (Test-Path $mcPin) -or ((Get-Content $mcPin -Raw).Trim() -ne $mcSha256)) {
    Write-Host "Fetching SQLite3 Multiple Ciphers $mcVersion"
    $mcTemp = Join-Path $vendor "sqlite3mc-download"
    Remove-Item $mcTemp -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $mcTemp | Out-Null
    try {
        $mcZip = Join-Path $mcTemp "sqlite3mc.zip"
        $mcUrl = "https://github.com/utelle/SQLite3MultipleCiphers/releases/download/v$mcVersion/sqlite3mc-$mcVersion-sqlite-$mcSqlite-amalgamation.zip"
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $mcUrl -OutFile $mcZip -UseBasicParsing
        if ((Get-FileHash $mcZip -Algorithm SHA256).Hash.ToLowerInvariant() -ne $mcSha256) {
            throw "SQLite3 Multiple Ciphers ${mcVersion}: the download does not match the pinned SHA-256."
        }
        Expand-Archive -Path $mcZip -DestinationPath (Join-Path $mcTemp "files")
        Remove-Item $mcDir -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Force (Join-Path $mcDir "include") | Out-Null
        Move-Item (Join-Path $mcTemp "files\sqlite3mc_amalgamation.c") $mcDir
        Move-Item (Join-Path $mcTemp "files\sqlite3.h") (Join-Path $mcDir "include")
        Set-Content -Path $mcPin -Value $mcSha256 -NoNewline -Encoding ascii
    } finally {
        Remove-Item $mcTemp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "Vendor ready: MEGA SDK $($sdkCommit.Substring(0, 10)), $($patches.Count) patches, SQLite3 Multiple Ciphers $mcVersion" -ForegroundColor Green
