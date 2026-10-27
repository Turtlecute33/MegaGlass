# SPDX-License-Identifier: GPL-3.0-only
#
# Fetches the MEGA SDK at a pinned commit and applies patches/.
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

Write-Host "Vendor ready: MEGA SDK $($sdkCommit.Substring(0, 10)), $($patches.Count) patches" -ForegroundColor Green
