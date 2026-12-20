# Uninstalls BepInEx and the NrftwLocal plugin from the game folder, then compares the folder with the baseline.
# Deletes:
#   - the files listed in tools\bepinex-installed-files.txt;
#   - the whole BepInEx\ and dotnet\ folders (including files generated at runtime: interop, cache,
#     config, plugins, logs...) if they are in that list;
#   - winhttp.dll, doorstop_config.ini, .doorstop_version if they are in it.
# NEVER deletes a file present in tools\game-files-baseline.txt.
# Also turns the offline mode off (tools\disable-offline.ps1, without -Force): our config_overrides.csv
# is removed from LocalLow and a file set aside (.nrftw-bak) is restored.
# Usage: tools\uninstall-mod.ps1 [-WhatIf]
# Exit code: 0 if the game folder is identical to the baseline, 1 otherwise.
param(
    [switch]$WhatIf
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\game-files.ps1')

Assert-GameNotRunning

# Offline mode: removes our config_overrides.csv from LocalLow (outside the game folder) and puts back
# any foreign file set aside. A foreign file is never touched here (no -Force).
Write-Host "Offline mode (config_overrides.csv in LocalLow):"
try {
    & (Join-Path $PSScriptRoot 'disable-offline.ps1') -WhatIf:$WhatIf
} catch {
    Write-Host "  ! $($_.Exception.Message)" -ForegroundColor Yellow
    Write-Host "  (continuing: this file does not belong to the mod)" -ForegroundColor Yellow
}
Write-Host ""

# Per-instance device settings (T-055): only the values created by the mod, never the game's own value.
$regKey = 'HKCU:\Software\Moon Studios\NoRestForTheWicked'
if (Test-Path $regKey) {
    foreach ($v in @((Get-Item $regKey).Property | Where-Object { $_ -match '^DeviceSettings_Key\.nrftw-inst\d+_h\d+$' })) {
        if ($WhatIf) { Write-Host "  WhatIf: would delete the registry value $v" }
        else { Remove-ItemProperty -Path $regKey -Name $v; Write-Host "Registry value deleted: $v" }
    }
}

Assert-GameDir
$base = Read-Baseline      # refuses if the baseline is missing
$listed = Read-InstalledList

$targets = @{}             # rel -> $true (files to delete)
$wholeDirs = New-Object System.Collections.Generic.List[string]

if (-not $listed -or $listed.Count -eq 0) {
    Write-Host "No installation list ($InstalledFile): nothing to delete."
} else {
    foreach ($rel in $listed) {
        if (-not (Test-AllowedAddition $rel)) {
            Write-Host "  ! skipped (not in the allow list): $rel" -ForegroundColor Yellow
            continue
        }
        $targets[$rel] = $true
        $first = ($rel -split '\\')[0]
        if ($rel -match '\\' -and $AllowedRootDirs -contains $first -and -not $wholeDirs.Contains($first)) {
            $wholeDirs.Add($first)
        }
    }
    # Full content of the BepInEx\ and dotnet\ folders (including what was generated at runtime)
    foreach ($d in $wholeDirs) {
        $full = Join-Path $GameDir $d
        if (Test-Path -LiteralPath $full) {
            Get-ChildItem -LiteralPath $full -Recurse -Force -File | ForEach-Object {
                $targets[(Get-RelPath $_.FullName)] = $true
            }
        }
    }
}

$deleted = 0; $protected = 0; $missing = 0
$keys = [string[]]$targets.Keys
if ($keys) { [Array]::Sort($keys, [StringComparer]::OrdinalIgnoreCase) }
foreach ($rel in $keys) {
    if ($base.ContainsKey($rel)) {
        Write-Host "  ! PROTECTED (original game file, not deleted): $rel" -ForegroundColor Red
        $protected++
        continue
    }
    $full = Join-Path $GameDir $rel
    if (-not (Test-Path -LiteralPath $full)) { $missing++; continue }
    if ($WhatIf) {
        Write-Host "  WhatIf: would delete $rel"
    } else {
        Remove-Item -LiteralPath $full -Force
    }
    $deleted++
}

# Empty folders under BepInEx\ and dotnet\ (deepest first), then the roots.
# A folder holding a baseline file cannot be empty here, so it is kept.
foreach ($d in $wholeDirs) {
    $full = Join-Path $GameDir $d
    if (-not (Test-Path -LiteralPath $full)) { continue }
    $dirs = @(Get-ChildItem -LiteralPath $full -Recurse -Force -Directory | Sort-Object { $_.FullName.Length } -Descending) +
            @(Get-Item -LiteralPath $full -Force)
    foreach ($dir in $dirs) {
        if ($WhatIf) { continue }
        if (-not (Get-ChildItem -LiteralPath $dir.FullName -Force)) {
            Remove-Item -LiteralPath $dir.FullName -Force
        }
    }
    if ($WhatIf) { Write-Host "  WhatIf: would delete the folder $d\" }
}

if ($WhatIf) {
    Write-Host "WhatIf: $deleted file(s) would be deleted, $protected protected, $missing already missing. Nothing was changed."
} else {
    Write-Host "Deleted: $deleted file(s); protected: $protected; already missing: $missing."
    if ($protected -eq 0 -and $listed.Count -gt 0 -and (Test-Path -LiteralPath $InstalledFile)) {
        Remove-Item -LiteralPath $InstalledFile -Force
        Write-Host "Installation list deleted: $InstalledFile"
    }
}

# Comparison with the baseline
Write-Host ""
Write-Host "Comparing the game folder with the baseline ($BaselineFile)..."
$diffs = Compare-GameToBaseline
if ($diffs.Count -eq 0) {
    Write-Host "OK: the game folder is identical to the baseline ($($base.Count) original files, nothing added, nothing changed)." -ForegroundColor Green
    exit 0
}
Write-Host "DIFFERENCES ($($diffs.Count)):" -ForegroundColor Yellow
$diffs | ForEach-Object { Write-Host "  $_" }
if ($WhatIf) { Write-Host "(WhatIf: differences of the current state, before any deletion)" }
exit 1
