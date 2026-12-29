# Functions shared by enable-offline.ps1, disable-offline.ps1 and offline-status.ps1.
# Dot-source this file: . (Join-Path $PSScriptRoot 'lib\offline.ps1')
# Compatible with Windows PowerShell 5.1.
#
# Format of config_overrides.csv: docs\re\config-overrides.md §2.
#   - mandatory header on line 1: Path,Configuration,Override (nothing before it, not even a comment);
#   - a line whose Path cell starts with '#' is a comment (ISIL l. 1981-1984);
#   - an entry only applies if (Application.dataPath + "/").StartsWith(Path) (case-sensitive).

. (Join-Path $PSScriptRoot 'game-files.ps1')    # $GameDir

$script:OverridesFileName = 'config_overrides.csv'
$script:OfflineMarker     = '# nrftw-local offline'          # start of line 2 of our file
$script:ForeignBackupExt  = '.nrftw-bak'                     # copy of a foreign file overwritten with -Force
$script:BuildFolderName   = '37081'                          # build folder added by the game under SavesPath
$script:DefaultLocalLow   = Join-Path $env:USERPROFILE 'AppData\LocalLow\Moon Studios\NoRestForTheWicked'

# Separate copy of the DataStore for offline play (D-005): <LocalLow>\NrftwLocal-Offline\DataStore.
$script:OfflineCopyParent = 'NrftwLocal-Offline'
function Get-OfflineCopyDir([string]$LocalLow) { Join-Path (Join-Path $LocalLow $script:OfflineCopyParent) 'DataStore' }

# Usual save folder names under LocalLow: Saves, DataStore, and any PTR save folder (e.g. SavesPTR202611).
function Get-UsualSaveDirNames([string]$LocalLow) {
    $names = New-Object System.Collections.Generic.List[string]
    foreach ($n in 'Saves', 'DataStore') { $names.Add($n) }
    if ($LocalLow -and (Test-Path -LiteralPath $LocalLow -PathType Container)) {
        Get-ChildItem -LiteralPath $LocalLow -Directory -Filter 'SavesPTR*' -ErrorAction SilentlyContinue |
            Sort-Object Name | ForEach-Object { if (-not $names.Contains($_.Name)) { $names.Add($_.Name) } }
    }
    return ,$names.ToArray()
}

# Active real save root under LocalLow (newest SavesPTR* if present on experimental builds, else DataStore).
function Get-ActiveRealSaveDir([string]$LocalLow) {
    if ($LocalLow -and (Test-Path -LiteralPath $LocalLow -PathType Container)) {
        $ptr = Get-ChildItem -LiteralPath $LocalLow -Directory -Filter 'SavesPTR*' -ErrorAction SilentlyContinue |
               Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($ptr) { return $ptr.FullName }
    }
    return Join-Path $LocalLow 'DataStore'
}

# Unity 6000.3+ (experimental build): BepInEx.Unity.IL2CPP 6.0.0-be.794 throws GenericMethod::GetMethod
# inside IL2CPPChainloader.SetupUnityLogging() unless [Logging] UnityLogListening = false.
function Ensure-BepInExUnityLogOff([string]$Game = $script:GameDir) {
    $cfgDir = Join-Path $Game 'BepInEx\config'
    $bepCfg = Join-Path $cfgDir 'BepInEx.cfg'
    if (-not (Test-Path -LiteralPath $bepCfg -PathType Leaf)) {
        New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null
        [IO.File]::WriteAllText($bepCfg, "[Logging]`r`nUnityLogListening = false`r`n", (New-Object Text.UTF8Encoding $false))
        return $true
    }
    $t = [IO.File]::ReadAllText($bepCfg)
    $t2 = [regex]::Replace($t, '(?s)(\[Logging\](?:(?!\n\[).)*?\nUnityLogListening\s*=\s*)true', '${1}false')
    if ($t2 -ne $t) {
        [IO.File]::WriteAllText($bepCfg, $t2, (New-Object Text.UTF8Encoding $false))
        return $true
    }
    return $false
}

# Sorted list "relative path <TAB> size <TAB> SHA256" of the files of a folder (comparison of copies).
function Get-TreeDigest([string]$Dir) {
    $root = (Resolve-Path -LiteralPath $Dir).ProviderPath.TrimEnd('\') + '\'
    $items = @(Get-ChildItem -LiteralPath $root -Recurse -Force -File | ForEach-Object {
        "{0}`t{1}`t{2}" -f $_.FullName.Substring($root.Length), $_.Length, (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    })
    [Array]::Sort($items, [StringComparer]::OrdinalIgnoreCase)
    return ,$items
}

function Get-OverridesFile([string]$LocalLow) { Join-Path $LocalLow $script:OverridesFileName }
function Get-ForeignBackupFile([string]$LocalLow) { (Get-OverridesFile $LocalLow) + $script:ForeignBackupExt }

# Same detection as launch-game.ps1 (Get-Process NoRestForTheWicked), widened with a wildcard like lib\game-files.ps1.
# $Name is only changed by the tests (tools\tests\test-offline-scripts.ps1).
function Get-GameProcess([string]$Name = 'NoRestForTheWicked*') {
    return @(Get-Process -Name $Name -ErrorAction SilentlyContinue)
}
function Assert-GameNotRunningNamed([string]$Name = 'NoRestForTheWicked*') {
    $p = Get-GameProcess $Name
    if ($p.Count -gt 0) {
        throw "The game is running (PID $($p.Id -join ', ')): operation refused. Close the game first."
    }
}

# Application.dataPath as Unity gives it on Windows: forward slashes, no trailing slash.
function Get-GameDataPath([string]$Game = $script:GameDir) {
    return ((Join-Path $Game 'NoRestForTheWicked_Data') -replace '\\', '/').TrimEnd('/')
}

# Prefix of the Path column: the drive letter of the game, in upper case, followed by ':/'.
# T-014 validated 'C:/' (dataPath starts with 'C:/Program Files (x86)/...'). A longer prefix
# (the full dataPath) would target the exact installation, but would break if Unity changed the case
# of a segment; the letter alone is the validated compromise.
function Get-PathPrefix([string]$Game = $script:GameDir) {
    $root = [IO.Path]::GetPathRoot($Game)
    if ($root -notmatch '^[A-Za-z]:') { throw "Cannot find the game's drive from '$Game'." }
    return $root.Substring(0, 1).ToUpperInvariant() + ':/'
}

# Reads the file as UTF-8 (BOM accepted, like the game) and returns its lines.
function Read-OverridesLines([string]$File) {
    $text = [IO.File]::ReadAllText($File, (New-Object System.Text.UTF8Encoding($false)))
    if ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) { $text = $text.Substring(1) }
    return [string[]]($text -split "`r?`n")
}

# Does the file carry our marker (line 2 starting with '# nrftw-local offline')?
function Test-OurOverridesFile([string]$File) {
    if (-not (Test-Path -LiteralPath $File -PathType Leaf)) { return $false }
    $lines = Read-OverridesLines $File
    return ($lines.Count -ge 2 -and $lines[0] -eq 'Path,Configuration,Override' -and $lines[1].StartsWith($script:OfflineMarker))
}

# Simplified parsing of the CSV, the way the game does it (no quote handling):
# returns a hashtable key -> value of the entries that apply to $DataPath (the last one wins),
# or $null if the header is invalid (the game then ignores the whole file).
function Read-EffectiveOverrides([string]$File, [string]$DataPath) {
    $lines = Read-OverridesLines $File
    if ($lines.Count -lt 1) { return $null }
    $h = ($lines[0] -split ',') | ForEach-Object { $_.Trim() }
    if ($h.Count -lt 3 -or $h[0] -cne 'Path' -or $h[1] -cne 'Configuration' -or $h[2] -cne 'Override') { return $null }
    $result = @{}
    $target = $DataPath + '/'
    for ($i = 1; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -eq '') { continue }
        $c = $lines[$i] -split ','
        $path = $c[0].Trim() -replace '\\', '/'
        if ($path.StartsWith('#')) { continue }
        if ($c.Count -lt 3) { continue }
        if (-not $target.StartsWith($path, [StringComparison]::Ordinal)) { continue }
        $result[$c[1].Trim()] = $c[2].Trim()
    }
    return $result
}

# ---------------------------------------------------------------------------------------------------------
# NrftwLocal plugin: Mode line of <game>\BepInEx\config\nrftw.local.cfg (T-022).
# The network silence hooks (T-024: SilenceNetwork, SilenceCrashReports) only act if Mode != Off.
# Target Mode when offline: Log, not Local. Local only adds the forcing of the safeguards (SoloGuards.cs):
#   A forces Realm.IsSoloRealm to true for ALL realms, including shared realms (authoritative
#     server): offline, the game would open them as local private realms instead of refusing
#     cleanly ("Cannot join a realm with null SavesBackend."), and EnsureSharedRealmHasRemoteSourceOnly
#     would no longer delete the local copy: a diverging copy of a shared realm;
#   B/B2 return null from StartSession (stuck loading screen), B3 blocks invitations: offline,
#     the game already cannot open any multiplayer session.
# Log keeps H1 to H5 active (NetSilence only tests Mode != Off) without changing how the game behaves.
# A Mode already set to Local (the user's choice) is kept.
$script:PluginCfgRel      = 'BepInEx\config\nrftw.local.cfg'
$script:PluginDllRel      = 'BepInEx\plugins\NrftwLocal\NrftwLocal.dll'
$script:PluginModeExt     = '.nrftw-mode'        # companion file: value of Mode before enable-offline
$script:OfflinePluginMode = 'Log'
$script:PluginModes       = @('Off', 'Log', 'Local')

function Get-PluginCfgFile([string]$Game = $script:GameDir) { Join-Path $Game $script:PluginCfgRel }
function Get-PluginModeFile([string]$Game = $script:GameDir) { (Get-PluginCfgFile $Game) + $script:PluginModeExt }
function Test-PluginInstalled([string]$Game = $script:GameDir) {
    return ((Test-Path -LiteralPath (Get-PluginCfgFile $Game) -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $Game $script:PluginDllRel) -PathType Leaf))
}

# Reads the cfg and keeps everything: BOM, end of each line (BepInEx mixes CRLF and LF), last line
# without an ending. Throws if the file is not valid UTF-8 (it could not be rewritten identically).
# Returns { Bom; Segs (Line, Eol); ModeIndex (-1 if absent from [General]); ModeValue }.
function Read-PluginCfg([string]$File) {
    $bytes = [IO.File]::ReadAllBytes($File)
    $bom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    $start = if ($bom) { 3 } else { 0 }
    $strict = New-Object System.Text.UTF8Encoding($false, $true)
    try { $text = $strict.GetString($bytes, $start, $bytes.Length - $start) }
    catch { throw "$File is not valid UTF-8: it is not changed." }
    $segs = New-Object System.Collections.Generic.List[object]
    $i = 0; $n = $text.Length
    while ($i -lt $n) {
        $j = $text.IndexOfAny([char[]]@("`r", "`n"), $i)
        if ($j -lt 0) { $segs.Add([pscustomobject]@{ Line = $text.Substring($i); Eol = '' }); break }
        $eol = if ($text[$j] -eq "`r" -and $j + 1 -lt $n -and $text[$j + 1] -eq "`n") { "`r`n" } else { [string]$text[$j] }
        $segs.Add([pscustomobject]@{ Line = $text.Substring($i, $j - $i); Eol = $eol })
        $i = $j + $eol.Length
    }
    $section = ''; $modeIndex = -1; $modeValue = $null
    for ($k = 0; $k -lt $segs.Count; $k++) {
        $t = $segs[$k].Line.Trim()
        if ($t -match '^\[(.+)\]$') { $section = $Matches[1].Trim(); continue }
        if ($section -ceq 'General' -and $segs[$k].Line -cmatch '^\s*Mode\s*=(.*)$') {
            $modeIndex = $k; $modeValue = $Matches[1].Trim(); break
        }
    }
    return [pscustomobject]@{ Bom = $bom; Segs = $segs; ModeIndex = $modeIndex; ModeValue = $modeValue }
}

# Rewrites only the value of the Mode line (spaces around '=' and line ending kept).
function Write-PluginCfgMode([string]$File, $Cfg, [string]$Value) {
    if ($Cfg.ModeIndex -lt 0) { throw "No Mode line in the [General] section of $File." }
    $seg = $Cfg.Segs[$Cfg.ModeIndex]
    if ($seg.Line -notmatch '^(\s*Mode\s*=\s*)(.*?)(\s*)$') { throw "Unreadable Mode line in $File." }
    $seg.Line = $Matches[1] + $Value + $Matches[3]
    $sb = New-Object System.Text.StringBuilder
    foreach ($s in $Cfg.Segs) { [void]$sb.Append($s.Line).Append($s.Eol) }
    $body = (New-Object System.Text.UTF8Encoding($false)).GetBytes($sb.ToString())
    if ($Cfg.Bom) { $body = [byte[]](0xEF, 0xBB, 0xBF) + $body }
    [IO.File]::WriteAllBytes($File, [byte[]]$body)
    $Cfg.ModeValue = $Value
}

# Normalized value (Off, Log, Local) or $null if unknown. BepInEx reads enums case-insensitively.
function ConvertTo-PluginMode([string]$Value) {
    if ($null -eq $Value) { return $null }
    foreach ($m in $script:PluginModes) { if ($m -ieq $Value.Trim()) { return $m } }
    return $null
}
