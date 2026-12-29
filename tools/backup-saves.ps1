# Timestamped copy of Saves\ and DataStore\ of No Rest for the Wicked to backups\, plus the offline copy
# NrftwLocal-Offline\ (D-005) if it exists.
# Manifests (relative path, size, SHA256):
#   - manifest.csv         : Saves\ and DataStore\ only (unchanged format, used by the test reports);
#   - manifest-offline.csv : NrftwLocal-Offline\ only, column Copy = offline (absent if there is no copy).
# restore-saves.ps1 only restores Saves\ and DataStore\: the offline copy is put back by hand from the backup.
# Usage: tools\backup-saves.ps1 [-Label prelaunch]
param(
    [string]$Label = 'manual',
    [string]$LocalLowPath = '',      # tests only (default: the game's LocalLow)
    [string]$BackupRoot = ''         # tests only (default: <project>\backups)
)
$ErrorActionPreference = 'Stop'

$src  = if ($LocalLowPath) { $LocalLowPath } else { Join-Path $env:USERPROFILE 'AppData\LocalLow\Moon Studios\NoRestForTheWicked' }
$root = if ($BackupRoot) { $BackupRoot } else { Join-Path (Split-Path $PSScriptRoot -Parent) 'backups' }
$dest = Join-Path $root ("{0}-{1}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $Label)
New-Item -ItemType Directory -Force $dest | Out-Null

$offlineName = 'NrftwLocal-Offline'
$usualNames = @('Saves', 'DataStore')
if (Test-Path -LiteralPath $src -PathType Container) {
    $usualNames += @(Get-ChildItem -LiteralPath $src -Directory -Filter 'SavesPTR*' -ErrorAction SilentlyContinue | Sort-Object Name | ForEach-Object { $_.Name })
}
foreach ($d in ($usualNames + @($offlineName))) {
    $p = Join-Path $src $d
    if (Test-Path -LiteralPath $p) { Copy-Item -LiteralPath $p -Destination $dest -Recurse -Force }
}

function Get-Manifest([string]$Dir, [string]$Copy) {
    if (-not (Test-Path -LiteralPath $Dir)) { return @() }
    return @(Get-ChildItem -LiteralPath $Dir -Recurse -File | ForEach-Object {
        $o = [ordered]@{
            Path   = $_.FullName.Substring($dest.Length + 1)
            Length = $_.Length
            SHA256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
        if ($Copy) { $o['Copy'] = $Copy }
        [pscustomobject]$o
    })
}

$manifest = @(foreach ($d in $usualNames) { Get-Manifest (Join-Path $dest $d) '' })
$manifest | Export-Csv (Join-Path $dest 'manifest.csv') -NoTypeInformation -Encoding UTF8
$offDir = Join-Path $dest $offlineName
if (Test-Path -LiteralPath $offDir) {
    Get-Manifest $offDir 'offline' | Export-Csv (Join-Path $dest 'manifest-offline.csv') -NoTypeInformation -Encoding UTF8
}
Write-Output $dest
