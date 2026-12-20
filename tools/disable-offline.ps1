# Turns the offline mode off: removes the config_overrides.csv written by enable-offline.ps1 and puts
# back the foreign file set aside (config_overrides.csv.nrftw-bak), if any.
# - refuses if the game is running;
# - deletes the CSV only if it carries our marker; a foreign file is refused, except with -Force
#   (it is then renamed to config_overrides.csv.nrftw-removed-<date>, never deleted);
# - puts back in <game>\BepInEx\config\nrftw.local.cfg the Mode value kept by enable-offline.ps1
#   (nrftw.local.cfg.nrftw-mode; Off if unreadable), only that line changes, then deletes this companion
#   file. Without a companion file, the cfg is left alone;
# - idempotent: nothing to do is not an error.
# Usage: tools\disable-offline.ps1 [-Force] [-WhatIf] [-GameDir <game folder>]
param(
    [string]$LocalLowPath = '',
    [switch]$Force,
    [switch]$WhatIf,
    [string]$GameDir = '',                     # default: lib\game-files.ps1
    [string]$GameProcessName = 'NoRestForTheWicked*'   # tests only
)
$ErrorActionPreference = 'Stop'
$gameDirArg = $GameDir
. (Join-Path $PSScriptRoot 'lib\offline.ps1')
if ($gameDirArg) { $script:GameDir = [IO.Path]::GetFullPath($gameDirArg).TrimEnd('\') }

if (-not $LocalLowPath) { $LocalLowPath = $DefaultLocalLow }
Assert-GameNotRunningNamed $GameProcessName

$pre = if ($WhatIf) { 'WhatIf: ' } else { '' }
$did = $false

# Plugin Mode, restored before anything else: it does not depend on LocalLow.
function Restore-PluginMode {
    $cfgFile  = Get-PluginCfgFile
    $modeFile = Get-PluginModeFile
    if (-not (Test-Path -LiteralPath $modeFile -PathType Leaf)) { return $false }
    $raw = [IO.File]::ReadAllText($modeFile).Trim()
    $old = ConvertTo-PluginMode $raw
    if (-not $old) {
        Write-Host "${pre}Unreadable kept value in $modeFile ('$raw'): Mode set back to Off." -ForegroundColor Yellow
        $old = 'Off'
    }
    if (-not (Test-Path -LiteralPath $cfgFile -PathType Leaf)) {
        Write-Host "${pre}$cfgFile missing: nothing to restore (previous Mode: $old)." -ForegroundColor Yellow
    } else {
        try {
            $cfg = Read-PluginCfg $cfgFile
            if ($cfg.ModeIndex -lt 0) { throw "no Mode line in [General]" }
            if ($cfg.ModeValue -cne $old) {
                if (-not $WhatIf) { Write-PluginCfgMode $cfgFile $cfg $old }
                Write-Host "${pre}Plugin: Mode = $old (was $($cfg.ModeValue)) in $cfgFile"
            } else {
                Write-Host "${pre}Plugin: Mode = $old (unchanged) in $cfgFile"
            }
        } catch {
            # The companion file is kept: the operation can be retried.
            Write-Host "${pre}Plugin: cfg not changed ($($_.Exception.Message)). Set Mode = $old by hand in $cfgFile, then delete $modeFile." -ForegroundColor Yellow
            return $true
        }
    }
    if (-not $WhatIf) { Remove-Item -LiteralPath $modeFile -Force }
    Write-Host "${pre}Deleted: $modeFile"
    return $true
}

if (Restore-PluginMode) { $did = $true }

if (-not (Test-Path -LiteralPath $LocalLowPath -PathType Container)) {
    Write-Host "Game data folder missing ($LocalLowPath): offline mode already off."
    exit 0
}
$csv = Get-OverridesFile $LocalLowPath
$bak = Get-ForeignBackupFile $LocalLowPath

if (Test-Path -LiteralPath $csv -PathType Leaf) {
    if (Test-OurOverridesFile $csv) {
        if (-not $WhatIf) { Remove-Item -LiteralPath $csv -Force }
        Write-Host "${pre}Deleted: $csv"
        $did = $true
    } elseif (-not $Force) {
        throw "$csv does not come from our scripts (no marker '$OfflineMarker'): it is not touched. Run again with -Force to set it aside."
    } else {
        $aside = "$csv.nrftw-removed-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        if (-not $WhatIf) { Move-Item -LiteralPath $csv -Destination $aside }
        Write-Host "${pre}Foreign file set aside (not deleted): $aside" -ForegroundColor Yellow
        $did = $true
    }
}

if (Test-Path -LiteralPath $bak -PathType Leaf) {
    if (-not $WhatIf) { Move-Item -LiteralPath $bak -Destination $csv }
    Write-Host "${pre}Restored: $bak -> $csv"
    $did = $true
}

if (-not $did) {
    Write-Host "Nothing to do: no $OverridesFileName from our scripts in $LocalLowPath (offline mode off), no plugin Mode to restore."
} elseif (-not $WhatIf) {
    Write-Host 'Offline mode OFF: at the next start, the game connects normally.' -ForegroundColor Green
}
exit 0
