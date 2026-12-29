# Moved from re-output\t038\compare.ps1 (T-041); used by tools\coop-check.ps1.
# Compares (read-only) Saves\, DataStore\ and NrftwLocal-Offline\ with the last prelaunch backup (manifest.csv and manifest-offline.csv).
$ErrorActionPreference = 'Stop'
$ll = Join-Path $env:USERPROFILE 'AppData\LocalLow\Moon Studios\NoRestForTheWicked'
$bk = Get-ChildItem (Join-Path (Split-Path $PSScriptRoot -Parent) 'backups') -Directory | Where-Object { $_.Name -like '*-prelaunch' } | Sort-Object Name | Select-Object -Last 1
$ref = @(Import-Csv (Join-Path $bk.FullName 'manifest.csv'))
$mo = Join-Path $bk.FullName 'manifest-offline.csv'
if (Test-Path $mo) { $ref += @(Import-Csv $mo) }
$cur = @{}
$dirs = @('Saves', 'DataStore', 'NrftwLocal-Offline')
if (Test-Path -LiteralPath $ll -PathType Container) {
    $dirs += @(Get-ChildItem -LiteralPath $ll -Directory -Filter 'SavesPTR*' -ErrorAction SilentlyContinue | Sort-Object Name | ForEach-Object { $_.Name })
}
foreach ($d in $dirs) {
    $dir = Join-Path $ll $d
    if (-not (Test-Path $dir)) { continue }
    Get-ChildItem -LiteralPath $dir -Recurse -File | ForEach-Object { $cur[$_.FullName.Substring($ll.Length + 1)] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
}
$diff = 0
foreach ($r in $ref) {
    if (-not $cur.ContainsKey($r.Path)) { "MISSING  $($r.Path)"; $diff++ }
    elseif ($cur[$r.Path] -ne $r.SHA256) { "MODIFIED $($r.Path)"; $diff++ }
    $cur.Remove($r.Path)
}
foreach ($k in $cur.Keys) { "NEW      $k"; $diff++ }
"BACKUP=$($bk.Name) REFERENCE_FILES=$($ref.Count) DIFFERENCES=$diff"
