# Tells whether the offline mode is active, which DataStore the game will use and whether the game is running.
# Read-only: modifies no file.
# Usage: tools\offline-status.ps1 [-GameDir <game folder>]
# Output: "KEY=value" lines (easy to read from a script), then a plain summary.
param(
    [string]$LocalLowPath = '',
    [string]$GameDir = '',                     # default: lib\game-files.ps1
    [string]$GameProcessName = 'NoRestForTheWicked*'   # tests only
)
$ErrorActionPreference = 'Stop'
$gameDirArg = $GameDir
. (Join-Path $PSScriptRoot 'lib\offline.ps1')
if ($gameDirArg) { $script:GameDir = [IO.Path]::GetFullPath($gameDirArg).TrimEnd('\') }

if (-not $LocalLowPath) { $LocalLowPath = $DefaultLocalLow }
$csv      = Get-OverridesFile $LocalLowPath
$bak      = Get-ForeignBackupFile $LocalLowPath
$dataPath = Get-GameDataPath
$sa       = Join-Path $GameDir "NoRestForTheWicked_Data\StreamingAssets\$OverridesFileName"

$exists  = Test-Path -LiteralPath $csv -PathType Leaf
$ours    = $exists -and (Test-OurOverridesFile $csv)
$eff     = @{}
$valid   = $true
# The game reads LocalLow then StreamingAssets; the last value wins.
foreach ($f in @($csv, $sa)) {
    if (-not (Test-Path -LiteralPath $f -PathType Leaf)) { continue }
    $r = Read-EffectiveOverrides $f $dataPath
    if ($null -eq $r) { if ($f -eq $csv) { $valid = $false }; continue }
    foreach ($k in $r.Keys) { $eff[$k] = $r[$k] }
}
$offline = $false
if ($eff.ContainsKey('ForceOfflineMode')) {
    $b = $false
    if ([bool]::TryParse($eff['ForceOfflineMode'], [ref]$b)) { $offline = $b }
}
$dsKey = if ($eff.ContainsKey('SavesPath') -and $eff['SavesPath']) { 'SavesPath' } elseif ($eff.ContainsKey('DataStorePath') -and $eff['DataStorePath']) { 'DataStorePath' } else { '' }
$ds = if ($dsKey) { $eff[$dsKey] } else { Get-ActiveRealSaveDir $LocalLowPath }
$dsKind = if ($dsKey) { 'override' } else { 'usual' }
$proc = Get-GameProcess $GameProcessName

Write-Output "OFFLINE=$(if ($offline) { 'active' } else { 'inactive' })"
Write-Output "CSV=$(if (-not $exists) { 'absent' } elseif ($ours) { 'nrftw-local' } else { 'foreign' })"
if ($exists -and -not $valid) { Write-Output 'CSV_INVALID=wrong header, the game ignores this file' }
Write-Output "DATASTORE=$ds ($dsKind)"
if ($dsKind -eq 'override' -and -not (Test-Path -LiteralPath $ds -PathType Container)) {
    Write-Output 'DATASTORE_MISSING=the given folder does not exist'
}
$copyDir = Get-OfflineCopyDir $LocalLowPath
Write-Output "OFFLINE_COPY=$copyDir ($(if (Test-Path -LiteralPath $copyDir -PathType Container) { 'present' } else { 'absent' }))"
Write-Output "BAK=$(if (Test-Path -LiteralPath $bak) { $bak } else { 'none' })"
Write-Output "STREAMINGASSETS_CSV=$(if (Test-Path -LiteralPath $sa) { 'present (takes precedence)' } else { 'absent' })"
Write-Output "GAME=$(if ($proc.Count -gt 0) { "running (PID $($proc.Id -join ', '))" } else { 'stopped' })"

# NrftwLocal plugin: the network silence (T-024) requires Mode != Off.
$pluginInstalled = Test-PluginInstalled
$pluginMode = 'unknown'
if (Test-Path -LiteralPath (Get-PluginCfgFile) -PathType Leaf) {
    try {
        $cfg = Read-PluginCfg (Get-PluginCfgFile)
        if ($cfg.ModeIndex -ge 0) { $pluginMode = $cfg.ModeValue }
    } catch { $pluginMode = 'unreadable' }
}
$modeNorm = ConvertTo-PluginMode $pluginMode
Write-Output "PLUGIN=$(if ($pluginInstalled) { 'installed' } else { 'absent' })"
Write-Output "PLUGIN_MODE=$pluginMode"
if (Test-Path -LiteralPath (Get-PluginModeFile) -PathType Leaf) {
    Write-Output "PLUGIN_MODE_BEFORE=$(([IO.File]::ReadAllText((Get-PluginModeFile))).Trim()) (restored by disable-offline.ps1)"
}
if ($offline -and $pluginInstalled -and $modeNorm -eq 'Off') {
    Write-Output 'WARNING=offline mode active but PLUGIN_MODE=Off: the network silence of the plugin is off (run tools\enable-offline.ps1 again, without -NoPlugin)'
} elseif ($offline -and -not $pluginInstalled) {
    Write-Output 'WARNING=offline mode active without the plugin: the residual traffic (Amplitude, Photon ping, old gatekeeper, Backtrace) is not cut'
}
Write-Output ''
if ($offline) {
    Write-Output "Offline mode active. The game will use this DataStore: $ds"
    Write-Output 'To go back online: tools\disable-offline.ps1'
} else {
    Write-Output 'Offline mode inactive: the game connects to the backend normally.'
    Write-Output 'To turn it on: tools\enable-offline.ps1 [-InitOfflineCopy | -DataStorePath <folder> | -UseRealDataStore]'
}
if ($proc.Count -gt 0) { Write-Output 'The game is running: a change will only take effect at the next start.' }
