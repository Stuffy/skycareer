<#
.SYNOPSIS
  Builds, packs and publishes a SkyCareer release to GitHub Releases (Velopack).

.EXAMPLE
  tools/release.ps1 -Version 0.2.0                # release notes = the "## 0.2.0" section of CHANGELOG.md
  tools/release.ps1 -Version 0.2.0 -Notes notes.md
  tools/release.ps1 -Version 0.2.0 -PackOnly      # build the installer locally, upload nothing

.NOTES
  Needs the MSFS 2024 SDK (so the release contains SimConnect) and, unless -PackOnly, a GitHub token with
  "Contents: Read and write" on the repo in the SKYCAREER_GH_TOKEN environment variable.
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$Notes,
    [switch]$PackOnly,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

# Velopack installs to %LOCALAPPDATA%\<PackId> and deletes that folder on uninstall. It must differ from
# %LOCALAPPDATA%\SkyCareer, where the careers database lives.
$packId = 'SkyCareerApp'
$publishDir = Join-Path $root 'publish'
$releaseDir = Join-Path $root 'releases'

function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
# The error names the failed command; the GitHub token is masked so it never ends up in logs.
function Invoke-Checked {
    & $args[0] $args[1..($args.Count - 1)]
    if ($LASTEXITCODE -ne 0) {
        $command = ($args | ForEach-Object { if ($token -and "$_" -eq $token) { '***' } else { $_ } }) -join ' '
        throw "Fehlgeschlagen: $command"
    }
}

$repoUrl = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.SkyCareerRepoUrl
if (-not $repoUrl -or $repoUrl -match 'OWNER') { throw "SkyCareerRepoUrl in Directory.Build.props ist nicht gesetzt." }
$token = $env:SKYCAREER_GH_TOKEN
if (-not $PackOnly -and -not $token) { throw "Umgebungsvariable SKYCAREER_GH_TOKEN fehlt." }
if ($Notes -and -not (Test-Path $Notes)) { throw "Release-Notes $Notes nicht gefunden." }
if (-not $PackOnly -and (git status --porcelain)) { throw "Es gibt nicht committete Änderungen – erst committen." }

# Without -Notes the version's CHANGELOG section becomes the release notes; the app's update banner shows them.
if (-not $Notes) {
    $lines = Get-Content (Join-Path $root 'CHANGELOG.md') -Encoding UTF8
    $start = -1
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match "^## \[?v?$([regex]::Escape($Version))\b") { $start = $i + 1; break }
    }
    if ($start -lt 0) { throw "CHANGELOG.md hat keinen Abschnitt '## $Version' – 'Unreleased' umbenennen?" }
    $end = $lines.Count
    for ($i = $start; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^## ') { $end = $i; break }
    }
    $section = ($lines[$start..($end - 1)] -join "`n").Trim()
    if (-not $section) { throw "Der Abschnitt '## $Version' in CHANGELOG.md ist leer." }
    $Notes = Join-Path ([IO.Path]::GetTempPath()) "skycareer-notes-$Version.md"
    [IO.File]::WriteAllText($Notes, $section, [Text.UTF8Encoding]::new($false))
}

Step 'Werkzeuge'
Invoke-Checked dotnet tool restore

if (-not $SkipTests) {
    Step 'Tests'
    Invoke-Checked dotnet test SkyCareer.sln -c Release
}

Step "Veröffentlichen $Version"
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
Invoke-Checked dotnet publish src/SkyCareer.App -c Release -r win-x64 --self-contained false "-p:Version=$Version" -o $publishDir
# A release without SimConnect would only work in replay mode.
if (-not (Test-Path (Join-Path $publishDir 'SimConnect.dll'))) { throw "SimConnect.dll fehlt im Build – MSFS 2024 SDK installiert?" }
if (-not (Test-Path (Join-Path $publishDir 'content\missions'))) { throw "Mitgelieferte Inhalte (content) fehlen im Build." }
if (-not (Test-Path (Join-Path $publishDir 'efb\package\html_ui\efb_ui\efb_apps\SkyCareerEfb\SkyCareerEfb.js'))) { throw "EFB-App (efb\package) fehlt im Build." }
if (-not (Test-Path (Join-Path $publishDir 'efb\web\index.html'))) { throw "EFB-Seite (efb\web) fehlt im Build." }

if (-not $PackOnly) {
    Step 'Letztes Release laden (für Delta-Updates)'
    Invoke-Checked dotnet vpk download github --repoUrl $repoUrl --token $token -o $releaseDir
}

Step 'Paket bauen'
$pack = @('vpk', 'pack', '-u', $packId, '-v', $Version, '-p', $publishDir, '-e', 'SkyCareer.App.exe', '-o', $releaseDir,
          '--packTitle', 'SkyCareer', '--packAuthors', 'SkyCareer',
          '--icon', 'src/SkyCareer.App/Assets/SkyCareer.ico',
          '--framework', 'net10-x64-desktop,webview2')
if ($Notes) { $pack += @('--releaseNotes', $Notes) }
Invoke-Checked dotnet @pack

if ($PackOnly) {
    Write-Host "`nInstaller: $releaseDir\$packId-win-Setup.exe" -ForegroundColor Green
    return
}

Step 'Auf GitHub hochladen'
Invoke-Checked dotnet vpk upload github --repoUrl $repoUrl --token $token -o $releaseDir --publish `
    --releaseName "SkyCareer $Version" --tag "v$Version"

Write-Host "`nRelease v$Version veröffentlicht: $repoUrl/releases/tag/v$Version" -ForegroundColor Green
