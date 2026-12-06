# SPDX-License-Identifier: GPL-3.0-only
#
# Publishes release <version>: builds the app, the installer MegaGlass-windows-<version>-setup.exe
# (build-app.ps1 -Setup) and the portable single exe MegaGlass-windows-<version>.exe
# (build-app.ps1 -Exe), writes SHA256SUMS, tags windows-v<version> and creates the GitHub release with the
# three files. Set <Version> in src\MegaGlass\MegaGlass.csproj and commit first.
#
#   .\scripts\release.ps1 0.1.0
#   .\scripts\release.ps1 0.1.0 -NotesFile notes.md   # the release text ({SETUP_SHA256}: the setup's
#                                                     # hash, {SHA256}: the portable exe's hash);
#                                                     # without it, generated from the commits
#   .\scripts\release.ps1 1.0.0 -Stable               # not a pre-release

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$NotesFile,
    [switch]$Stable
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

if (git status --porcelain) { throw "Commit or stash the changes first." }
[xml]$project = Get-Content (Join-Path $root "src\MegaGlass\MegaGlass.csproj")
$projectVersion = ($project.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if ($projectVersion -ne $Version) { throw "src\MegaGlass\MegaGlass.csproj has version $projectVersion, not $Version." }
if (git tag --list "windows-v$Version") { throw "The tag windows-v$Version exists already." }
# The notes start at the previous Windows release.
$previous = git tag --list "windows-v*" --sort=-v:refname | Select-Object -First 1

& (Join-Path $PSScriptRoot "build-app.ps1") -Exe -Setup

$dist = Join-Path $root "dist"
$setupExe = Join-Path $dist "MegaGlass-windows-$Version-setup.exe"
$exe = Join-Path $dist "MegaGlass-windows-$Version.exe"
foreach ($file in $setupExe, $exe) { if (-not (Test-Path $file)) { throw "$file was not built." } }
$setupHash = (Get-FileHash $setupExe -Algorithm SHA256).Hash.ToLowerInvariant()
$hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
$sums = Join-Path $dist "SHA256SUMS"
# The format of sha256sum: the hash, two spaces, the file name; LF line ends.
[IO.File]::WriteAllText($sums, "$setupHash  $(Split-Path $setupExe -Leaf)`n$hash  $(Split-Path $exe -Leaf)`n")
Write-Host "SHA-256 $setupHash (setup)"
Write-Host "SHA-256 $hash (portable)"

git tag "windows-v$Version"
git push --quiet origin HEAD "windows-v$Version"
if ($LASTEXITCODE -ne 0) { throw "git push failed" }

# Not "latest": the latest release of the repo must be an Android release, for Zapstore and APK
# updaters.
$arguments = @("release", "create", "windows-v$Version", $setupExe, $exe, $sums, "--title", "MegaGlass for Windows $Version", "--latest=false")
if ($NotesFile) {
    # {SETUP_SHA256} and {SHA256} in the notes become the hashes of the setup and of the portable exe.
    $notes = Join-Path $dist "release-notes.md"
    [IO.File]::WriteAllText($notes, (Get-Content $NotesFile -Raw).Replace("{SETUP_SHA256}", $setupHash).Replace("{SHA256}", $hash))
    $arguments += @("--notes-file", $notes)
} else {
    $arguments += "--generate-notes"
    if ($previous) { $arguments += @("--notes-start-tag", $previous) }
}
if (-not $Stable) { $arguments += "--prerelease" }
gh @arguments
if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }
