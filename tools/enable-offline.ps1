# Turns on the game's offline mode: writes config_overrides.csv in LocalLow (ForceOfflineMode=true,
# and DataStorePath). No game file is touched (rule 1); Saves\ and DataStore\ are only
# backed up, or read for the copy (rule 2). File format: docs\re\config-overrides.md, validated by T-014.
# - refuses if the game is running;
# - DataStore used by the game (D-005: separate copy by default), only one of these choices:
#     -InitOfflineCopy   creates <LocalLow>\NrftwLocal-Offline\DataStore by copying DataStore\ (only read, copy
#                        checked by SHA256), refuses if the copy already exists, then uses it;
#     (nothing)          uses that copy if it exists, otherwise refuses;
#     -DataStorePath <d> uses the folder <d>;
#     -UseRealDataStore  uses the usual DataStore\ (the game writes to it directly);
# - backs up Saves\ and DataStore\ (tools\backup-saves.ps1 -Label offline-enable), except with -SkipBackup;
# - a config_overrides.csv that is not ours is refused, except with -Force (copied to .nrftw-bak);
# - NrftwLocal plugin installed: Mode goes from Off to Log in <game>\BepInEx\config\nrftw.local.cfg so that the
#   network silence hooks (T-024) become active; only that line changes, the old value is kept in
#   nrftw.local.cfg.nrftw-mode (put back by disable-offline.ps1). Why Log and not Local: lib\offline.ps1.
#   With -NoPlugin, the cfg is left alone. Plugin missing: just a warning.
# Usage: tools\enable-offline.ps1 [-InitOfflineCopy | -DataStorePath <folder> | -UseRealDataStore] [-Force]
#                                  [-NoPlugin] [-GameDir <game folder>]
# Reverse: tools\disable-offline.ps1
param(
    [string]$DataStorePath = '',
    [switch]$InitOfflineCopy,
    [switch]$UseRealDataStore,
    [string]$LocalLowPath = '',
    [switch]$SkipBackup,                       # tests only
    [switch]$Force,
    [switch]$NoPlugin,
    [string]$GameDir = '',                     # default: lib\game-files.ps1
    [string]$GameProcessName = 'NoRestForTheWicked*'   # tests only
)
$ErrorActionPreference = 'Stop'
$gameDirArg = $GameDir
. (Join-Path $PSScriptRoot 'lib\offline.ps1')
if ($gameDirArg) { $script:GameDir = [IO.Path]::GetFullPath($gameDirArg).TrimEnd('\') }

if (-not $LocalLowPath) { $LocalLowPath = $DefaultLocalLow }
Assert-GameNotRunningNamed $GameProcessName

if (-not (Test-Path -LiteralPath $LocalLowPath -PathType Container)) {
    throw "Game data folder not found: $LocalLowPath. Start the game once normally before turning the offline mode on."
}
$LocalLowPath = (Resolve-Path -LiteralPath $LocalLowPath).ProviderPath
$csv = Get-OverridesFile $LocalLowPath
$bak = Get-ForeignBackupFile $LocalLowPath

# --- Choice of the DataStore (D-005) ---
$choices = @($InitOfflineCopy.IsPresent, $UseRealDataStore.IsPresent, [bool]$DataStorePath) | Where-Object { $_ }
if (@($choices).Count -gt 1) {
    throw "-InitOfflineCopy, -DataStorePath and -UseRealDataStore exclude each other: give only one."
}
$copyDir = Get-OfflineCopyDir $LocalLowPath
$realDS  = Join-Path $LocalLowPath 'DataStore'
$dsKind  = ''
if ($InitOfflineCopy) {
    if (Test-Path -LiteralPath $copyDir) {
        throw "The offline copy already exists: $copyDir. It is not overwritten. Run again without -InitOfflineCopy to use it."
    }
    if (-not (Test-Path -LiteralPath $realDS -PathType Container)) {
        throw "Usual DataStore not found: $realDS. Nothing to copy."
    }
    $dsKind = 'offline copy (created now)'
} elseif ($UseRealDataStore) {
    $dsKind = 'usual (-UseRealDataStore)'
} elseif (-not $DataStorePath) {
    if (-not (Test-Path -LiteralPath $copyDir -PathType Container)) {
        throw "No offline copy ($copyDir). Run with -InitOfflineCopy to create it (recommended), or -UseRealDataStore to play on the usual DataStore."
    }
    $DataStorePath = $copyDir
    $dsKind = 'offline copy'
}

# --- DataStorePath: absolute root of the DataStore, without the build folder, forward slashes ---
$dsValue = ''
if ($InitOfflineCopy) {
    if ($copyDir -match '[,"]') { throw "The path of the copy contains a comma or a quote (CSV separators): $copyDir" }
    $dsValue = $copyDir -replace '\\', '/'
} elseif ($DataStorePath) {
    if (-not $dsKind) { $dsKind = 'chosen folder (-DataStorePath)' }
    if (-not [IO.Path]::IsPathRooted($DataStorePath)) {
        $DataStorePath = Join-Path (Get-Location).ProviderPath $DataStorePath
    }
    $full = [IO.Path]::GetFullPath($DataStorePath).TrimEnd('\', '/')
    if ((Split-Path $full -Leaf) -eq $BuildFolderName) {
        Write-Host "Warning: the path ends with the build folder '$BuildFolderName'. The game adds it itself; it is removed: $(Split-Path $full -Parent)" -ForegroundColor Yellow
        $full = (Split-Path $full -Parent).TrimEnd('\', '/')
    }
    if (-not (Test-Path -LiteralPath $full -PathType Container)) {
        throw "The DataStorePath folder does not exist: $full. Create it (or copy a DataStore into it) first."
    }
    $gameRoot = $GameDir.TrimEnd('\') + '\'
    if (($full + '\').StartsWith($gameRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "DataStorePath must not be inside the game folder: $full"
    }
    if ($full -match '[,"]') {
        throw "DataStorePath must not contain a comma or a quote (CSV separators): $full"
    }
    $dsValue = $full -replace '\\', '/'
}

# --- Existing file ---
$state = 'new'
if (Test-Path -LiteralPath $csv -PathType Leaf) {
    if (Test-OurOverridesFile $csv) {
        $state = 'rewritten (already created by our scripts)'
    } elseif (-not $Force) {
        throw "A $OverridesFileName that does not come from our scripts already exists: $csv. It is not changed. Run again with -Force to set it aside as $(Split-Path $bak -Leaf) (restored by disable-offline.ps1)."
    } elseif (Test-Path -LiteralPath $bak) {
        throw "A file set aside already exists: $bak. It is not overwritten. Put it back or delete it yourself, then run again."
    } else {
        $state = 'new (foreign file set aside)'
    }
}

# --- Backup of the saves (rule 2) ---
if (-not $SkipBackup) {
    $bk = & (Join-Path $PSScriptRoot 'backup-saves.ps1') -Label 'offline-enable' -LocalLowPath $LocalLowPath
    Write-Host "Backup of Saves\ and DataStore\: $bk"
} else {
    Write-Host 'Backup skipped (-SkipBackup, tests only).' -ForegroundColor Yellow
}

# --- Creation of the offline copy: DataStore\ is only read ---
# Copied to a temporary sibling folder, checked file by file (SHA256), then renamed. On failure, the
# partial folder is left as is (nothing is deleted) and the CSV is not written.
if ($InitOfflineCopy) {
    $parent = Split-Path $copyDir -Parent
    New-Item -ItemType Directory -Force $parent | Out-Null
    $partial = Join-Path $parent ("DataStore.partial-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    $srcDigest = Get-TreeDigest $realDS
    Copy-Item -LiteralPath $realDS -Destination $partial -Recurse
    $cpyDigest = Get-TreeDigest $partial
    $srcAfter  = Get-TreeDigest $realDS
    if (($srcDigest -join "`n") -cne ($cpyDigest -join "`n")) {
        throw "The copy is incomplete or differs from the original: $partial (left for inspection). The offline mode is not turned on."
    }
    if (($srcDigest -join "`n") -cne ($srcAfter -join "`n")) {
        throw "DataStore\ changed during the copy (is the game running?): copy left in $partial. The offline mode is not turned on."
    }
    Rename-Item -LiteralPath $partial -NewName 'DataStore'
    Write-Host "Offline copy created: $copyDir ($($srcDigest.Count) file(s), same SHA256 as DataStore\)"
}

if ($state -like 'new (foreign file*') {
    Copy-Item -LiteralPath $csv -Destination $bak
    Write-Host "Existing file set aside: $bak"
}

# --- Writing: UTF-8 without BOM, CRLF ---
$prefix = Get-PathPrefix
$stamp = (Get-Date).ToString('yyyy-MM-ddTHH:mm:sszzz')
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add('Path,Configuration,Override')
$lines.Add("$OfflineMarker $stamp")
$lines.Add("$prefix,ForceOfflineMode,true")
if ($dsValue) { $lines.Add("$prefix,DataStorePath,$dsValue") }
$text = ($lines -join "`r`n") + "`r`n"
[IO.File]::WriteAllText($csv, $text, (New-Object System.Text.UTF8Encoding($false)))

# --- NrftwLocal plugin: Mode != Off so that the network silence (T-024) becomes active ---
$cfgFile  = Get-PluginCfgFile
$modeFile = Get-PluginModeFile
$pluginMsg = ''
$pluginWarn = $false
if ($NoPlugin) {
    $pluginMsg = "not changed (-NoPlugin): $cfgFile"
} elseif (-not (Test-PluginInstalled)) {
    $pluginWarn = $true
    $pluginMsg = "NrftwLocal plugin missing ($cfgFile or $PluginDllRel not found): the residual traffic (Amplitude, Photon ping, old gatekeeper, Backtrace) will NOT be cut. Install the plugin (Install.cmd, then start the game once), then run this script again."
} else {
    try {
        $cfg = Read-PluginCfg $cfgFile
        if ($cfg.ModeIndex -lt 0) {
            throw "no Mode line in [General] of $cfgFile (start the game once with the plugin to regenerate it)"
        }
        $cur = $cfg.ModeValue
        $keep = (ConvertTo-PluginMode $cur) -eq 'Local'
        $target = if ($keep) { $cur } else { $OfflinePluginMode }
        if (-not (Test-Path -LiteralPath $modeFile)) {
            # Once only: the value before the first enable, even if the script is run again.
            [IO.File]::WriteAllText($modeFile, "$cur`r`n", (New-Object System.Text.UTF8Encoding($false)))
        }
        if ($cur -cne $target) {
            Write-PluginCfgMode $cfgFile $cfg $target
            $pluginMsg = "Mode = $target (before: $cur, kept in $(Split-Path $modeFile -Leaf))"
        } elseif ($keep) {
            $pluginMsg = "Mode = $cur kept (Local also turns the network silence on)"
        } else {
            $pluginMsg = "Mode = $cur (already set)"
        }
    } catch {
        $pluginWarn = $true
        $pluginMsg = "cfg not changed: $($_.Exception.Message). The residual traffic will not be cut if Mode is Off."
    }
}

# --- Summary ---
Write-Host ''
Write-Host 'Offline mode ON.' -ForegroundColor Green
Write-Host "  File        : $csv ($state)"
Write-Host "  Path prefix : $prefix (game dataPath: $(Get-GameDataPath))"
if ($dsValue) {
    Write-Host "  DataStore   : $dsValue (${dsKind}: progress separate from the online progress)"
} else {
    Write-Host "  DataStore   : $(Join-Path $LocalLowPath 'DataStore') (usual folder: the game writes to it directly)"
}
if ($pluginWarn) { Write-Host "  Plugin      : WARNING, $pluginMsg" -ForegroundColor Yellow }
else { Write-Host "  Plugin      : $pluginMsg" }
$sa = Join-Path $GameDir "NoRestForTheWicked_Data\StreamingAssets\$OverridesFileName"
if (Test-Path -LiteralPath $sa) {
    Write-Host "  Warning: $sa exists and takes precedence over LocalLow (the game reads it last)." -ForegroundColor Yellow
}
Write-Host ''
Write-Host 'To go back online: tools\disable-offline.ps1'
