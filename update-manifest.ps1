<#
.SYNOPSIS
    Adds a release to manifest.json, the plugin repository file Jellyfin reads.
.DESCRIPTION
    Jellyfin (Dashboard -> Plugins -> Repositories) reads manifest.json to list the plugin and its versions.
    Each version points at a zip built by build.ps1 and carries the zip's MD5 checksum.
    Running it again for the same version replaces that version's entry.
.EXAMPLE
    .\update-manifest.ps1 -Version 1.0.0.0 -ZipPath dist\theme-songs-dl_1.0.0.0.zip `
        -SourceUrl https://github.com/<owner>/theme-songs-dl/releases/download/v1.0.0.0/theme-songs-dl_1.0.0.0.zip
#>
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$ZipPath,
    [Parameter(Mandatory = $true)][string]$SourceUrl,
    [string]$Changelog = "",
    [string]$TargetAbi = "12.4.0.0",
    [string]$ManifestPath = (Join-Path $PSScriptRoot "manifest.json")
)

$ErrorActionPreference = "Stop"

$plugin = [ordered]@{
    guid        = "53e0a0ce-06cc-4818-9b97-b8969ca84971"
    name        = "Theme Songs DL"
    description = "Downloads theme songs (from ThemerrDB) and theme videos (the title's trailer) for TV shows and movies, automatically and for new titles as they are added."
    overview    = "Theme songs and theme videos for your library"
    owner       = "theme-songs-dl"
    category    = "General"
    versions    = @()
}

# Keep the versions already published, except an older entry for this same version.
$versions = @()
if (Test-Path $ManifestPath) {
    $existing = @(Get-Content -Raw $ManifestPath | ConvertFrom-Json) |
        Where-Object { $_.guid -eq $plugin.guid } |
        Select-Object -First 1
    if ($existing) {
        $versions = @($existing.versions | Where-Object { $_.version -ne $Version })
    }
}

$entry = [ordered]@{
    version   = $Version
    changelog = $Changelog
    targetAbi = $TargetAbi
    sourceUrl = $SourceUrl
    checksum  = (Get-FileHash -Algorithm MD5 $ZipPath).Hash.ToLowerInvariant()
    timestamp = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
}

# Newest first.
$plugin.versions = @(@($entry) + $versions | Sort-Object { [version]$_.version } -Descending)

$json = ConvertTo-Json -InputObject @($plugin) -Depth 10
[System.IO.File]::WriteAllText($ManifestPath, $json + "`n", (New-Object System.Text.UTF8Encoding $false))
Write-Host "Updated $ManifestPath with version $Version"
