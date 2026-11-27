# Publishes a new DeskBot version as a GitHub release, in the form the built-in updater expects:
#   DeskBot-win-x64.exe, DeskBot-win-arm64.exe and SHA256SUMS.txt, under the tag v<Version>.
# Usage: raise <Version> in DeskBot.csproj, commit and push, then run:  powershell -File release.ps1 "What changed"
param([string]$Notes = "")

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$gh = (Get-Command gh -ErrorAction SilentlyContinue).Source
if (-not $gh) { $gh = "C:\Program Files\GitHub CLI\gh.exe" }
if (-not (Test-Path $gh)) { throw "GitHub CLI (gh) not found. Install it with: winget install GitHub.cli" }

$version = ([xml](Get-Content DeskBot.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> found in DeskBot.csproj." }
$tag = "v$version"

if (git status --porcelain) { throw "There are uncommitted changes. Commit them first, so the release matches the code." }
# "release not found" is the normal answer here; in Windows PowerShell its error output must not stop the script.
$ErrorActionPreference = "Continue"
& $gh release view $tag *> $null
$exists = $LASTEXITCODE -eq 0
$ErrorActionPreference = "Stop"
if ($exists) { throw "Release $tag already exists. Raise <Version> in DeskBot.csproj first." }

# Full path: Set-Location does not change the working folder that cmd.exe sees.
cmd /c (Join-Path $PSScriptRoot "build.cmd")
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

$out = Join-Path $PSScriptRoot "dist\release"
New-Item -ItemType Directory -Force $out | Out-Null
Get-ChildItem $out | Remove-Item -Force
Copy-Item dist\win-x64\DeskBot.exe   (Join-Path $out "DeskBot-win-x64.exe")
Copy-Item dist\win-arm64\DeskBot.exe (Join-Path $out "DeskBot-win-arm64.exe")

$sums = Get-ChildItem $out -Filter *.exe | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
}
[IO.File]::WriteAllLines((Join-Path $out "SHA256SUMS.txt"), [string[]]$sums)

if (-not $Notes) { $Notes = "DeskBot $version" }
& $gh release create $tag (Join-Path $out "DeskBot-win-x64.exe") (Join-Path $out "DeskBot-win-arm64.exe") (Join-Path $out "SHA256SUMS.txt") `
    --title "DeskBot $version" --notes $Notes
if ($LASTEXITCODE -ne 0) { throw "Creating the release failed." }
Write-Host "Released $tag. Every DeskBot with auto-update installs it at its next start."
