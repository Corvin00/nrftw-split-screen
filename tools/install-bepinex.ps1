# Installs BepInEx 6 BE (Unity IL2CPP win-x64) in the game folder, by ADDING files only.
# - generates tools\game-files-baseline.txt if it is missing (original state of the game)
# - extracts the zip to a temporary folder, lists the files that would be written
# - refuses if one of these files already exists and does not come from a previous BepInEx installation
#   (-Force: reinstall BepInEx over BepInEx; a file of the baseline is NEVER overwritten)
# - writes tools\bepinex-installed-files.txt (exact list of the added files)
# Usage: tools\install-bepinex.ps1 [-WhatIf] [-Force] [-Zip <path>]
param(
    [switch]$WhatIf,
    [switch]$Force,
    [string]$Zip = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\game-files.ps1')

Assert-GameNotRunning
Assert-GameDir

# 1. Baseline (read-only on the game; generated even with -WhatIf, it is a file of this project)
if (-not (Test-Path -LiteralPath $BaselineFile)) { Write-Baseline }
$base = Read-Baseline

# 2. Source zip
if (-not $Zip) {
    $dl = Join-Path $ToolsDir 'bin\_downloads'
    $cand = Get-ChildItem -LiteralPath $dl -Filter 'BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.*.zip' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending
    if (-not $cand) { throw "BepInEx zip not found in $dl. Run Install.cmd." }
    $Zip = $cand[0].FullName
}
$zipHash = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash
Write-Host "Source: $Zip"
Write-Host "SHA256: $zipHash"

# 3. Extraction to a temporary folder
Add-Type -AssemblyName System.IO.Compression.FileSystem
$tmp = Join-Path $env:TEMP ("nrftw-bepinex-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($Zip, $tmp)

    # Zip files not needed for loading and outside the allow list: not installed.
    $skip = @('changelog.txt')
    $files = Get-ChildItem -LiteralPath $tmp -Recurse -Force -File | ForEach-Object {
        $_.FullName.Substring($tmp.Length + 1)
    } | Where-Object { $skip -notcontains $_ } | Sort-Object

    $previous = @{}
    foreach ($p in (Read-InstalledList)) { $previous[$p] = $true }

    $problems = New-Object System.Collections.Generic.List[string]
    $toCopy   = New-Object System.Collections.Generic.List[string]
    foreach ($rel in $files) {
        if (-not (Test-AllowedAddition $rel)) { $problems.Add("not in the allow list: $rel"); continue }
        if ($base.ContainsKey($rel)) { $problems.Add("original game file (baseline): $rel"); continue }
        $dest = Join-Path $GameDir $rel
        if (Test-Path -LiteralPath $dest) {
            if (-not $previous.ContainsKey($rel)) {
                $problems.Add("already exists and does not come from a listed BepInEx installation: $rel")
                continue
            }
            if (-not $Force) {
                $problems.Add("already exists (previous BepInEx installation; use -Force to reinstall): $rel")
                continue
            }
        }
        $toCopy.Add($rel)
    }
    # BepInEx\ or dotnet\ folders present without an installation list: unknown origin.
    if ($previous.Count -eq 0) {
        foreach ($d in $AllowedRootDirs + $AllowedRootFiles) {
            if (Test-Path -LiteralPath (Join-Path $GameDir $d)) {
                $problems.Add("'$d' already exists in the game but $InstalledFile is missing: unknown origin")
            }
        }
    }

    Write-Host ""
    Write-Host "Files to be written in the game folder: $($toCopy.Count)"
    $toCopy | Where-Object { $_ -notmatch '^dotnet\\' } | ForEach-Object { Write-Host "  + $_" }
    $nDotnet = ($toCopy | Where-Object { $_ -match '^dotnet\\' }).Count
    if ($nDotnet) { Write-Host "  + dotnet\... ($nDotnet files, embedded .NET runtime)" }
    Write-Host "Not installed (not in the allow list): $($skip -join ', ')"

    if ($problems.Count) {
        Write-Host ""
        Write-Host "REFUSED: conflicts found, no file was written." -ForegroundColor Red
        $problems | ForEach-Object { Write-Host "  ! $_" -ForegroundColor Red }
        throw "Installation refused ($($problems.Count) conflict(s))."
    }

    if ($WhatIf) {
        Write-Host ""
        Write-Host "WhatIf: dry run finished, nothing was written in the game folder."
        return
    }

    # 4. Write the list BEFORE copying (an interrupted copy can still be uninstalled)
    $all = @{}
    foreach ($p in $previous.Keys) { $all[$p] = $true }
    foreach ($p in $toCopy) { $all[$p] = $true }
    $list = [string[]]$all.Keys
    [Array]::Sort($list, [StringComparer]::OrdinalIgnoreCase)
    $header = @(
        "# Files added to the game folder by tools\install-bepinex.ps1 (read by tools\uninstall-mod.ps1)",
        "# Installed on $((Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ'))",
        "# Zip: $(Split-Path $Zip -Leaf)",
        "# SHA256 of the zip: $zipHash",
        "# The folders generated at runtime (BepInEx\interop, cache, config, plugins, logs...) are removed with BepInEx\."
    )
    Write-Utf8Bom $InstalledFile ($header + $list)

    # 5. Copy
    foreach ($rel in $toCopy) {
        $src  = Join-Path $tmp $rel
        $dest = Join-Path $GameDir $rel
        $dir  = Split-Path $dest -Parent
        if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        Copy-Item -LiteralPath $src -Destination $dest -Force
    }
    # Empty folders expected by BepInEx (plugins, patchers)
    Get-ChildItem -LiteralPath $tmp -Recurse -Force -Directory | ForEach-Object {
        $d = Join-Path $GameDir ($_.FullName.Substring($tmp.Length + 1))
        if (-not (Test-Path -LiteralPath $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
    }

    # 6. Check (Defender may delete winhttp.dll: blocker B-004)
    Start-Sleep -Seconds 3
    $bad = New-Object System.Collections.Generic.List[string]
    foreach ($rel in $toCopy) {
        $dest = Join-Path $GameDir $rel
        if (-not (Test-Path -LiteralPath $dest)) { $bad.Add("missing after the copy: $rel"); continue }
        $h1 = (Get-FileHash -LiteralPath (Join-Path $tmp $rel) -Algorithm SHA256).Hash
        $h2 = (Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash
        if ($h1 -ne $h2) { $bad.Add("different content after the copy: $rel") }
    }
    if ($bad.Count) {
        $bad | ForEach-Object { Write-Host "  ! $_" -ForegroundColor Red }
        if ($bad -match 'winhttp\.dll') {
            Write-Host "winhttp.dll is gone or was changed, probably by Windows Defender or another antivirus. Check its history, then run Install.cmd again." -ForegroundColor Red
        }
        throw "Incomplete installation. Uninstall.cmd restores the original state."
    }
    Write-Host ""
    Write-Host "BepInEx installed: $($toCopy.Count) files copied and verified (sha256)."
    Write-Host "List: $InstalledFile"
    # Unity 6000.3+ (experimental build): disable UnityLogListening before first launch so IL2CPPChainloader does not crash.
    $bepCfgDir = Join-Path $GameDir 'BepInEx\config'
    $bepCfg = Join-Path $bepCfgDir 'BepInEx.cfg'
    if (-not (Test-Path -LiteralPath $bepCfg -PathType Leaf)) {
        New-Item -ItemType Directory -Force -Path $bepCfgDir | Out-Null
        [IO.File]::WriteAllText($bepCfg, "[Logging]`r`nUnityLogListening = false`r`n", (New-Object Text.UTF8Encoding $false))
        Write-Host "Pre-configured BepInEx.cfg: UnityLogListening = false (required for Unity 6000.3+)."
    } else {
        $bt = [IO.File]::ReadAllText($bepCfg)
        $bt2 = [regex]::Replace($bt, '(?s)(\[Logging\](?:(?!\n\[).)*?\nUnityLogListening\s*=\s*)true', '${1}false')
        if ($bt2 -ne $bt) {
            [IO.File]::WriteAllText($bepCfg, $bt2, (New-Object Text.UTF8Encoding $false))
            Write-Host "Updated BepInEx.cfg: UnityLogListening = false (required for Unity 6000.3+)."
        }
    }
}
finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
