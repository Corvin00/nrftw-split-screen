# Functions shared by install-bepinex.ps1, uninstall-mod.ps1 and deploy-mod.ps1.
# Dot-source this file: . (Join-Path $PSScriptRoot 'lib\game-files.ps1')
# Compatible with Windows PowerShell 5.1.

$script:RepoDir       = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
# Locations specific to this PC (portable version): tools\pc-settings.json, written by tools\install-portable.ps1, else detection.
$script:PcSettingsFile = Join-Path $script:RepoDir 'tools\pc-settings.json'
$script:PcSettings = if (Test-Path -LiteralPath $script:PcSettingsFile) { Get-Content -LiteralPath $script:PcSettingsFile -Raw -Encoding UTF8 | ConvertFrom-Json } else { $null }

# Game folder: Steam's default location, else the libraries declared in steamapps\libraryfolders.vdf (read-only).
function Find-GameDir {
    $default = 'C:\Program Files (x86)\Steam\steamapps\common\NoRestForTheWicked'
    if (Test-Path -LiteralPath (Join-Path $default 'GameAssembly.dll')) { return $default }
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if ($steam) {
        $steam = $steam.Replace('/', '\')
        $libs = @($steam)
        $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
        if (Test-Path -LiteralPath $vdf) {
            $libs += [regex]::Matches([IO.File]::ReadAllText($vdf), '"path"\s+"([^"]+)"') | ForEach-Object { $_.Groups[1].Value.Replace('\\', '\') }
        }
        foreach ($l in $libs) {
            $g = Join-Path $l 'steamapps\common\NoRestForTheWicked'
            if (Test-Path -LiteralPath (Join-Path $g 'GameAssembly.dll')) { return $g }
        }
    }
    return $default
}
$script:GameDir       = if ($script:PcSettings -and $script:PcSettings.GameDir) { $script:PcSettings.GameDir } else { Find-GameDir }
$script:NucleusDirDefault = if ($script:PcSettings -and $script:PcSettings.NucleusDir) { $script:PcSettings.NucleusDir } else { 'C:\Games\NucleusCoop' }
$script:ExpectedBuildId = '22928553'      # game build for which the plugin's hooks are verified
function Get-GameBuildId {
    $acf = Join-Path (Split-Path (Split-Path $script:GameDir -Parent) -Parent) 'appmanifest_1371980.acf'
    if (-not (Test-Path -LiteralPath $acf)) { return '' }
    if ([IO.File]::ReadAllText($acf) -match '"buildid"\s+"(\d+)"') { return $Matches[1] }
    return ''
}
$script:ToolsDir      = Join-Path $script:RepoDir 'tools'
$script:BaselineFile  = Join-Path $script:ToolsDir 'game-files-baseline.txt'
$script:InstalledFile = Join-Path $script:ToolsDir 'bepinex-installed-files.txt'

# Only additions allowed in the game folder (absolute rule 1).
$script:AllowedRootFiles = @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version')
$script:AllowedRootDirs  = @('BepInEx', 'dotnet')

function Assert-GameNotRunning {
    $p = Get-Process -Name 'NoRestForTheWicked*' -ErrorAction SilentlyContinue
    if ($p) {
        throw "The game is running (PID $($p.Id -join ', ')): operation refused. Close the game first."
    }
}

function Assert-GameDir {
    if (-not (Test-Path -LiteralPath (Join-Path $script:GameDir 'GameAssembly.dll'))) {
        throw "Game folder not found or incomplete: $script:GameDir"
    }
}

function Get-RelPath([string]$FullPath) {
    $root = $script:GameDir.TrimEnd('\') + '\'
    if (-not $FullPath.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path outside the game folder: $FullPath"
    }
    return $FullPath.Substring($root.Length)
}

# Is a relative path in the allow list of additions?
function Test-AllowedAddition([string]$Rel) {
    if ($Rel -match '(^|\\)\.\.(\\|$)' -or $Rel -match ':' -or $Rel.StartsWith('\')) { return $false }
    $first = ($Rel -split '\\')[0]
    if ($Rel -notmatch '\\') {
        return ($script:AllowedRootFiles -contains $first)
    }
    return ($script:AllowedRootDirs -contains $first)
}

# Should this file be hashed? Files at the root, DLL/EXE outside NoRestForTheWicked_Data,
# and global-metadata.dat. The rest of the assets (~48 GB): size + date only.
function Test-HashedFile([string]$Rel) {
    if ($Rel -notmatch '\\') { return $true }
    if ($Rel -like 'NoRestForTheWicked_Data\*') {
        return ($Rel -like '*\global-metadata.dat')
    }
    return ($Rel -match '\.(dll|exe)$')
}

# Snapshot of the game folder: hashtable rel -> object {Rel, Size, MTime, Sha256}
function Get-GameSnapshot([switch]$NoHash) {
    $snap = @{}
    Get-ChildItem -LiteralPath $script:GameDir -Recurse -Force -File | ForEach-Object {
        $rel = Get-RelPath $_.FullName
        $hash = '-'
        if (-not $NoHash -and (Test-HashedFile $rel)) {
            $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
        $snap[$rel] = [pscustomobject]@{
            Rel    = $rel
            Size   = $_.Length
            MTime  = $_.LastWriteTimeUtc.ToString('yyyy-MM-ddTHH:mm:ss.fffffffZ')
            Sha256 = $hash
        }
    }
    return $snap
}

function Write-Baseline {
    Assert-GameDir
    foreach ($d in $script:AllowedRootDirs + $script:AllowedRootFiles) {
        if (Test-Path -LiteralPath (Join-Path $script:GameDir $d)) {
            throw "Cannot create the baseline: '$d' already exists in the game folder (is BepInEx already installed?). The baseline must describe the original game. Remove the other mod loader or check the folder first."
        }
    }
    Write-Host "Creating the baseline, the list of the original game files (this may take a moment)..."
    $snap = Get-GameSnapshot
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# Baseline of the original files of No Rest for the Wicked (do not edit by hand)")
    $lines.Add("# Created on $((Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')) by tools\install-bepinex.ps1")
    $lines.Add("# Folder: $script:GameDir")
    $lines.Add("# Format: relative_path<TAB>size<TAB>modified_UTC<TAB>sha256 ('-' = not hashed)")
    $lines.Add("# Folders: relative_path\<TAB>DIR (the original game contains empty folders)")
    $keys = [string[]]$snap.Keys
    [Array]::Sort($keys, [StringComparer]::OrdinalIgnoreCase)
    foreach ($k in $keys) {
        $e = $snap[$k]
        $lines.Add(("{0}`t{1}`t{2}`t{3}" -f $e.Rel, $e.Size, $e.MTime, $e.Sha256))
    }
    $dirs = [string[]](Get-ChildItem -LiteralPath $script:GameDir -Recurse -Force -Directory | ForEach-Object { Get-RelPath $_.FullName })
    [Array]::Sort($dirs, [StringComparer]::OrdinalIgnoreCase)
    foreach ($d in $dirs) { $lines.Add("$d\`tDIR") }
    $utf8 = New-Object System.Text.UTF8Encoding($true)
    [IO.File]::WriteAllLines($script:BaselineFile, $lines, $utf8)
    Write-Host "Baseline written: $script:BaselineFile ($($keys.Count) files)"
}

function Read-Baseline {
    if (-not (Test-Path -LiteralPath $script:BaselineFile)) {
        throw "Baseline missing: $script:BaselineFile. It is created by Install.cmd before the installation."
    }
    $base = @{}
    $script:BaselineDirs = @{}
    foreach ($line in [IO.File]::ReadAllLines($script:BaselineFile)) {
        if ($line -eq '' -or $line.StartsWith('#')) { continue }
        $f = $line -split "`t"
        if ($f[1] -eq 'DIR') { $script:BaselineDirs[$f[0].TrimEnd('\')] = $true; continue }
        $base[$f[0]] = [pscustomobject]@{ Rel = $f[0]; Size = [int64]$f[1]; MTime = $f[2]; Sha256 = $f[3] }
    }
    return $base
}

# Compares the game folder with the baseline. Returns the list of differences (empty = identical).
function Compare-GameToBaseline {
    $base = Read-Baseline
    $snap = Get-GameSnapshot -NoHash
    $diffs = New-Object System.Collections.Generic.List[string]
    $keys = [string[]]$base.Keys
    [Array]::Sort($keys, [StringComparer]::OrdinalIgnoreCase)
    foreach ($k in $keys) {
        $b = $base[$k]
        if (-not $snap.ContainsKey($k)) { $diffs.Add("MISSING   $k"); continue }
        $s = $snap[$k]
        if ($s.Size -ne $b.Size) { $diffs.Add("SIZE      $k ($($b.Size) -> $($s.Size))"); continue }
        if ($s.MTime -ne $b.MTime) { $diffs.Add("DATE      $k ($($b.MTime) -> $($s.MTime))"); continue }
        if ($b.Sha256 -ne '-') {
            $h = (Get-FileHash -LiteralPath (Join-Path $script:GameDir $k) -Algorithm SHA256).Hash
            if ($h -ne $b.Sha256) { $diffs.Add("CONTENT   $k (different sha256)") }
        }
    }
    $extra = [string[]]($snap.Keys | Where-Object { -not $base.ContainsKey($_) })
    if ($extra) {
        [Array]::Sort($extra, [StringComparer]::OrdinalIgnoreCase)
        foreach ($k in $extra) { $diffs.Add("ADDED     $k") }
    }
    # Folders added or gone (empty folders do not show up in the file list)
    $baseDirs = @{}
    foreach ($d in $script:BaselineDirs.Keys) { $baseDirs[$d] = $true }
    foreach ($k in $keys) {
        $p = Split-Path $k -Parent
        while ($p) { $baseDirs[$p] = $true; $p = Split-Path $p -Parent }
    }
    $curDirs = @{}
    Get-ChildItem -LiteralPath $script:GameDir -Recurse -Force -Directory | ForEach-Object {
        $rel = Get-RelPath $_.FullName
        $curDirs[$rel] = $true
        if (-not $baseDirs.ContainsKey($rel)) { $diffs.Add("FOLDER+ $rel\") }
    }
    foreach ($d in $script:BaselineDirs.Keys) {
        if (-not $curDirs.ContainsKey($d)) { $diffs.Add("FOLDER- $d\") }
    }
    return ,$diffs
}

function Read-InstalledList {
    if (-not (Test-Path -LiteralPath $script:InstalledFile)) { return @() }
    return [string[]]([IO.File]::ReadAllLines($script:InstalledFile) | Where-Object { $_ -ne '' -and -not $_.StartsWith('#') })
}

function Write-Utf8Bom([string]$Path, [string[]]$Lines) {
    $utf8 = New-Object System.Text.UTF8Encoding($true)
    [IO.File]::WriteAllLines($Path, $Lines, $utf8)
}
