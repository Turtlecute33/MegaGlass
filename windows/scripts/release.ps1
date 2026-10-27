# SPDX-License-Identifier: GPL-3.0-only
#
# Publishes release <version>: builds the app and packs it into the single exe
# MegaGlass-windows-<version>.exe (build-app.ps1 -Exe), writes SHA256SUMS, tags v<version> and
# creates the GitHub release with both files. Set <Version> in src\MegaGlass\MegaGlass.csproj and
# commit first.
#
#   .\scripts\release.ps1 0.1.0
#   .\scripts\release.ps1 0.1.0 -NotesFile notes.md   # the release text ({SHA256}: the exe's hash);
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
if (git tag --list "v$Version") { throw "The tag v$Version exists already." }

& (Join-Path $PSScriptRoot "build-app.ps1") -Exe

$dist = Join-Path $root "dist"
$exe = Join-Path $dist "MegaGlass-windows-$Version.exe"
if (-not (Test-Path $exe)) { throw "$exe was not built." }
$hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
$sums = Join-Path $dist "SHA256SUMS"
# The format of sha256sum: the hash, two spaces, the file name; LF line ends.
[IO.File]::WriteAllText($sums, "$hash  $(Split-Path $exe -Leaf)`n")
Write-Host "SHA-256 $hash"

git tag "v$Version"
git push --quiet origin HEAD "v$Version"
if ($LASTEXITCODE -ne 0) { throw "git push failed" }

$arguments = @("release", "create", "v$Version", $exe, $sums, "--title", "MegaGlass $Version")
if ($NotesFile) {
    # {SHA256} in the notes becomes the hash of the exe.
    $notes = Join-Path $dist "release-notes.md"
    [IO.File]::WriteAllText($notes, (Get-Content $NotesFile -Raw).Replace("{SHA256}", $hash))
    $arguments += @("--notes-file", $notes)
} else {
    $arguments += "--generate-notes"
}
if (-not $Stable) { $arguments += "--prerelease" }
gh @arguments
if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }
