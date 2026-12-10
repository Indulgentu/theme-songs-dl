<#
.SYNOPSIS
    Builds the plugin and packages it as a Jellyfin plugin zip.
.DESCRIPTION
    The zip has the plugin files at its top level, the layout Jellyfin expects when it installs
    a plugin from a repository. For a manual install, unzip it into a new folder named
    ThemeSongsDl_<version> inside Jellyfin's plugins folder.
.EXAMPLE
    .\build.ps1 -Version 1.0.1.0 -Changelog "Fix movie folders"
#>
param(
    [string]$Version = "1.0.0.0",
    [string]$Changelog = "",
    [string]$TargetAbi = "12.4.0.0"
)

$ErrorActionPreference = "Stop"

$root = $PSScriptRoot
$project = Join-Path $root "Jellyfin.Plugin.ThemeSongsDl"
$publishDir = Join-Path $root "artifacts/publish"
$stageDir = Join-Path $root "artifacts/package"
$distDir = Join-Path $root "dist"
$zipPath = Join-Path $distDir "theme-songs-dl_$Version.zip"

Remove-Item -Recurse -Force $publishDir, $stageDir -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stageDir, $distDir | Out-Null

dotnet publish $project -c Release -o $publishDir --nologo `
    "-p:Version=$Version" "-p:AssemblyVersion=$Version" "-p:FileVersion=$Version"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# The plugin dll plus its third-party dependencies; Jellyfin provides everything else.
Copy-Item (Join-Path $publishDir "*.dll") $stageDir

$meta = [ordered]@{
    category    = "General"
    changelog   = $Changelog
    description = "Downloads theme songs (ThemerrDB) and theme videos (trailers) for TV shows and movies."
    guid        = "53e0a0ce-06cc-4818-9b97-b8969ca84971"
    name        = "Theme Songs DL"
    overview    = "Theme songs and theme videos for your library"
    owner       = "theme-songs-dl"
    targetAbi   = $TargetAbi
    timestamp   = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    version     = $Version
    status      = "Active"
    autoUpdate  = $false
    imagePath   = ""
    assemblies  = @()
}
# Written as UTF-8 without a byte order mark.
[System.IO.File]::WriteAllText((Join-Path $stageDir "meta.json"), ($meta | ConvertTo-Json), (New-Object System.Text.UTF8Encoding $false))

Remove-Item -Force $zipPath -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath

$checksum = (Get-FileHash -Algorithm MD5 $zipPath).Hash.ToLowerInvariant()

Write-Host ""
Write-Host "Package:  $zipPath"
Write-Host "MD5:      $checksum"
Get-ChildItem $stageDir | ForEach-Object { Write-Host "  $($_.Name)" }

# Let callers (such as the release workflow) pick up the results.
[pscustomobject]@{ ZipPath = $zipPath; Checksum = $checksum; Version = $Version }
