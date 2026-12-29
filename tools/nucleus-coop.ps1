# Split-screen local co-op session with Nucleus Co-op (T-041, milestone J6), offline only.
#   tools\nucleus-coop.ps1 -DataStoreBase <folder> [-Players 2] [-NucleusDir C:\Games\NucleusCoop]
#       prepares -> starts Nucleus (SteamAppId=1371980 in ITS environment only, D-007) -> waits until it closes -> restores
#   tools\nucleus-coop.ps1 -PrepareOnly -DataStoreBase <folder>   preparation only (Nucleus is then started by hand)
#   tools\nucleus-coop.ps1 -Characters -DataStoreBase <folder>    same session, WITHOUT co-op or pilot: each window stays in the menu, to
#       create or play characters alone (T-049). Co-op then uses the last character played on each side.
#   -JoinDelay <seconds>: time each guest waits in the menu before entering (45 by default, 0 to 600, T-054). In all cases it also
#       waits for player 1 to be in game (wait-host): entering first, it would open its own realm.
#   -FriendlyFire: keeps the game's friendly fire. Without this parameter, it is off in all instances (T-050).
#   tools\nucleus-coop.ps1 -Restore                                restore only (safe to run again)
# Preparation: refuses if the game or Nucleus is running, if Steam is not running, if the buildid has changed, if the plugin or the
# handler is missing, if a folder <base>\inst<N> is missing; backs up Saves\ and DataStore\ (backup-saves.ps1); offline mode (enable-offline.ps1
# -DataStorePath <base>); copies each nrftw.local.inst<N>.cfg to re-output\nucleus-session\ then writes the co-op config: instance 1 hosts the
# relay 127.0.0.1:47015, the others are clients, pilot reduced to "menu -> character -> solo realm -> coop-start" (no quit: the
# player is in control afterwards). Each instance: last character played, prologue finished (coop-last); for N >= 2, characters also present
# in another instance are excluded, and "CoopN" is created (clone) if it has no character of its own.
# Realm (T-052): the last one chosen in the menu for this character. The world played is always player 1's; if a guest has no
# realm, the mod creates one for it, "Coop", only used to enter the session.
# Restore: original cfg files put back byte for byte, offline mode off (disable-offline.ps1: plugin Mode restored), check
# of the game folder (only the additions allowed by rule 1) and of the attributes of the original files.
param(
    [string]$DataStoreBase = '',
    [ValidateRange(2, 4)][int]$Players = 2,
    [string]$NucleusDir = '',             # default: tools\pc-settings.json, else C:\Games\NucleusCoop
    [switch]$PrepareOnly,
    [switch]$Characters,
    [switch]$ManualMenu,
    [switch]$FriendlyFire,
    [ValidateRange(0, 600)][int]$JoinDelay = 45,
    [switch]$Restore
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\offline.ps1')       # $GameDir, Get-GameProcess, $DefaultLocalLow, $PluginDllRel
if (-not $NucleusDir) { $NucleusDir = $NucleusDirDefault }
$Repo = Split-Path $PSScriptRoot -Parent
$Sess = Join-Path $Repo 're-output\nucleus-session'
$State = Join-Path $Sess 'state.json'
$CfgDir = Join-Path $GameDir 'BepInEx\config'

function Invoke-Restore {
    if ((Get-GameProcess).Count -gt 0) { throw 'The game is still running: quit it through its menus (then close Nucleus) before restoring the settings.' }
    if (Test-Path -LiteralPath $State) {
        $st = Get-Content -LiteralPath $State -Raw | ConvertFrom-Json
        foreach ($c in @($st.Cfgs)) {
            $bk = Join-Path $Sess "cfg-$($c.Name)"
            if ($c.Existed -and (Test-Path -LiteralPath $bk)) { Copy-Item -LiteralPath $bk -Destination (Join-Path $CfgDir $c.Name) -Force }
            elseif (-not $c.Existed) { Remove-Item -LiteralPath (Join-Path $CfgDir $c.Name) -ErrorAction SilentlyContinue }
            Write-Output "CFG_RESTORED=$($c.Name)"
        }
        Remove-Item -LiteralPath $State
    }
    & (Join-Path $PSScriptRoot 'disable-offline.ps1') | Out-Null
    foreach ($f in Get-ChildItem $CfgDir -Filter 'nrftw.local*.cfg') {
        Select-String -LiteralPath $f.FullName -Pattern '^(Mode|TestAutoContinue|TestDriver|LocalCoop|LocalCoopHost) = (Log|Local|true)' |
            ForEach-Object { Write-Host "WARNING $($f.Name): $($_.Line)" -ForegroundColor Yellow }
    }
    & (Join-Path $PSScriptRoot 'offline-status.ps1') | Where-Object { $_ -match '^(OFFLINE|PLUGIN_MODE)=' }
    . (Join-Path $PSScriptRoot 'lib\game-files.ps1')
    $diffs = Compare-GameToBaseline      # returns a list as a single object: assign it before enumerating it
    $bad = @($diffs | Where-Object { -not ($_ -match '^(ADDED|FOLDER\+)\s+(.+)$' -and (Test-AllowedAddition $Matches[2].Trim())) })
    Write-Output "GAME_FOLDER_UNEXPECTED_CHANGES=$($bad.Count)"; $bad | Select-Object -First 20 | ForEach-Object { Write-Output "  $_" }
    $attr = @(Get-ChildItem -LiteralPath $GameDir -Recurse -File -Force | Where-Object { -not (Test-AllowedAddition (Get-RelPath $_.FullName)) -and $_.Attributes -ne 'Archive' })
    Write-Output "ORIGINAL_FILES_WITH_CHANGED_ATTRIBUTES=$($attr.Count)"
    Write-Output "GAME_PROCESSES=$((Get-GameProcess).Count)"
}

if ($Restore) { Invoke-Restore; return }

# --- Preconditions ---
if (-not $DataStoreBase) { throw '-DataStoreBase <folder> is required (it contains inst1, inst2...).' }
if ((Get-GameProcess).Count -gt 0) { throw 'The game is already running: session refused (Nucleus would close all its instances at the end).' }
if (Get-Process -Name NucleusCoop -ErrorAction SilentlyContinue) { throw 'Nucleus is already open: close it, then run this again.' }
if (-not $PrepareOnly -and -not (Get-Process steam -ErrorAction SilentlyContinue)) { throw 'Steam is not running: start Steam first, the game needs it.' }
$build = Get-GameBuildId
if ($build -ne $ExpectedBuildId) { throw "Unsupported game version (buildid '$build' instead of $ExpectedBuildId): the mod must be adapted." }
if (-not (Test-Path -LiteralPath (Join-Path $GameDir $PluginDllRel))) { throw 'NrftwLocal plugin missing: run Install.cmd first.' }
if (-not (Test-PluginInstalled)) { throw 'The game has not been started with the mod yet: start it through Steam up to the main menu, quit it, then try again.' }
$minPlugin = [version]'0.9.11'  # coop-check reads the English log texts of 0.9.11
$plugVer = [version]([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $GameDir $PluginDllRel)).FileVersion)
if ($plugVer -lt $minPlugin) { throw "Installed plugin $plugVer, at least $minPlugin is needed: run Install.cmd first." }
$handler = Join-Path $NucleusDir 'handlers\NoRestForTheWicked.js'
if (-not (Test-Path -LiteralPath $handler)) { throw "Handler missing in ${NucleusDir}: run Install.cmd first." }
if (Test-Path -LiteralPath $State) { throw "The settings of the previous session were not restored: run tools\nucleus-coop.ps1 -Restore first." }
if (-not [IO.Path]::IsPathRooted($DataStoreBase)) { throw "DataStoreBase must be an absolute path: $DataStoreBase" }
$base = [IO.Path]::GetFullPath($DataStoreBase).TrimEnd('\')
if (($base + '\').StartsWith($GameDir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'DataStoreBase is inside the game folder: refused.' }
$forbidden = @(Get-UsualSaveDirNames $DefaultLocalLow | ForEach-Object { Join-Path $DefaultLocalLow $_ }) + @(Get-OfflineCopyDir $DefaultLocalLow)
foreach ($bad in $forbidden) {
    if (($base + '\').StartsWith($bad.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "DataStoreBase refused (usual saves or offline copy): $base" }
}
for ($n = 1; $n -le $Players; $n++) { if (-not (Test-Path -LiteralPath (Join-Path $base "inst$n"))) { throw "Missing folder: $base\inst$n. Run Install.cmd first." } }

# T-052: co-op is played in a realm of player 1; the mod never creates one for them (they choose it in the game menu).
if (-not $Characters -and -not $ManualMenu) {
    $hasRealm = @(Get-ChildItem -LiteralPath (Join-Path $base 'inst1') -Recurse -File -Filter '*Realm_*.cerimal' -ErrorAction SilentlyContinue)
    if ($hasRealm.Count -eq 0) {
        throw 'Player 1 has no realm: run Create-characters.cmd, create a realm in window 1 and enter it once.'
    }
}

# --- Preparation ---
New-Item -ItemType Directory -Force $Sess | Out-Null
$bk = & (Join-Path $PSScriptRoot 'backup-saves.ps1') -Label 'prelaunch'
Write-Output "BACKUP=$bk"
& (Join-Path $PSScriptRoot 'enable-offline.ps1') -DataStorePath $base | Out-Null

function Set-Key([string]$text, [string]$section, [string]$key, [string]$value) {
    $pat = '(?m)^' + [regex]::Escape($key) + ' = .*$'
    if ($text -match $pat) { return [regex]::Replace($text, $pat, ($key + ' = ' + $value).Replace('$', '$$')) }
    $hdr = '[' + $section + ']'
    $i = $text.IndexOf($hdr)
    if ($i -ge 0) { $j = $i + $hdr.Length; return $text.Substring(0, $j) + "`r`n`r`n" + $key + ' = ' + $value + "`r`n" + $text.Substring($j) }
    return $text.TrimEnd() + "`r`n`r`n" + $hdr + "`r`n`r`n" + $key + ' = ' + $value + "`r`n"
}
# BepInEx console off (its window belongs to the game process) and UnityLogListening off (required on Unity 6000.3.30f1
# where Il2CppInterop GenericMethod::GetMethod fails inside SetupUnityLogging).
$bepCfg = Join-Path $CfgDir 'BepInEx.cfg'
if (Test-Path -LiteralPath $bepCfg) {
    $t = [IO.File]::ReadAllText($bepCfg)
    $t2 = [regex]::Replace($t, '(?s)(\[Logging\.Console\](?:(?!\n\[).)*?\nEnabled = )true', '${1}false')
    $t2 = [regex]::Replace($t2, '(?s)(\[Logging\](?:(?!\n\[).)*?\nUnityLogListening = )true', '${1}false')
    if ($t2 -notmatch '(?s)\[Logging\.Disk\](?:(?!\n\[).)*?\nEnabled = true') { throw 'BepInEx.cfg: [Logging.Disk] Enabled must be true (mod logs).' }
    if ($t2 -ne $t) { [IO.File]::WriteAllText($bepCfg, $t2, (New-Object Text.UTF8Encoding $false)); Write-Output 'BEPINEX_CFG_UPDATED=console:off,unitylog:off' }
}
# GUIDs of the characters of each instance, read from the file names (read-only).
function Get-CharacterIds([int]$n) {
    @(Get-ChildItem -LiteralPath (Join-Path $base "inst$n") -Recurse -File -Filter '*Character_*.cerimal' |
        ForEach-Object { if ($_.Name -match '(?:^|_)Character_([0-9a-fA-F-]{36})\.cerimal$') { $Matches[1].ToLowerInvariant() } } | Sort-Object -Unique)
}
$cfgs = @()
$common = Join-Path $CfgDir 'nrftw.local.cfg'
for ($n = 1; $n -le $Players; $n++) {
    $name = "nrftw.local.inst$n.cfg"; $cfg = Join-Path $CfgDir $name
    $existed = Test-Path -LiteralPath $cfg
    if ($existed) { Copy-Item -LiteralPath $cfg -Destination (Join-Path $Sess "cfg-$name") -Force } else { Copy-Item -LiteralPath $common -Destination $cfg }
    $cfgs += [pscustomobject]@{ Name = $name; Existed = $existed }
    $cmd = Join-Path $Sess "commands-inst$n.txt"
    $lines = @("# T-041 Nucleus session, instance ${n}: starts the co-op, then the player is in control", 'wait-menu')
    if ($Characters) { $lines = @("# T-049 'characters' session, instance ${n}: no pilot") }
    elseif ($ManualMenu) { $lines = @("# Manual menu co-op session, instance ${n}: no auto-enter, players choose on the main menu") }
    elseif ($n -eq 1) { $lines += 'select-character coop-last', 'ensure-solo-realm', 'coop-start' }
    else {
        $mine = @(Get-CharacterIds $n)
        $others = @(for ($k = 1; $k -le $Players; $k++) { if ($k -ne $n) { Get-CharacterIds $k } })
        $shared = @($mine | Where-Object { $others -contains $_ })
        $own = @($mine | Where-Object { $others -notcontains $_ })
        if ($own.Count -gt 0) { $lines += ('select-character coop-last' + $(if ($shared.Count) { ':' + ($shared -join ',') })) }
        else { $lines += 'select-character last', "clone-character Coop$n" }
        $lines += 'ensure-solo-realm', "wait-host $JoinDelay", 'coop-start'
    }
    [IO.File]::WriteAllLines($cmd, $lines, (New-Object Text.UTF8Encoding $false))
    $x = [IO.File]::ReadAllText($cfg)
    foreach ($kv in @(
        @('General', 'TestAutoContinue', 'true'), @('General', 'TestDriver', $(if ($Characters -or $ManualMenu) { 'false' } else { 'true' })), @('General', 'TestAllowCreateRealm', $(if (-not $Characters -and -not $ManualMenu -and $n -ge 2) { 'true' } else { 'false' })),   # T-052: entry realm of the guests
        @('General', 'TestCommandsFile', $cmd), @('General', 'TestScreenshotDir', (Join-Path $Sess "shots-inst$n")),
        @('Instance', 'IndependentInput', 'true'), @('Instance', 'GamepadSlot', '-1'), @('Instance', 'InheritMode', 'true'),
        @('Instance', 'DataStoreBase', $base),
        @('Coop', 'LocalCoop', $(if ($Characters) { 'false' } else { 'true' })), @('Coop', 'LocalCoopHost', $(if ($n -eq 1) { 'true' } else { 'false' })),
        @('Coop', 'LocalCoopFriendlyFire', $(if ($FriendlyFire) { 'true' } else { 'false' })),   # same value everywhere
        @('Coop', 'LocalCoopFakeStart', 'false'), @('Coop', 'LocalCoopDiag', 'false'), @('Coop', 'LocalCoopAllowLan', 'false'),
        @('Coop', 'LocalCoopBindAddress', '127.0.0.1'), @('Coop', 'LocalCoopHostAddress', '127.0.0.1'), @('Coop', 'LocalCoopPort', '47015'),
        @('Coop', 'LocalCoopDistinctCharacterId', $(if ($ManualMenu) { 'true' } else { 'false' })), @('Coop', 'LocalCoopPersistRealm', 'true'), @('Coop', 'LocalCoopRelaySaveDir', ''))) {
        $x = Set-Key $x $kv[0] $kv[1] $kv[2]
    }
    [IO.File]::WriteAllText($cfg, $x, (New-Object Text.UTF8Encoding $false))
    Write-Output "CFG=$name (host=$($n -eq 1)); pilot=$cmd"
}
[IO.File]::WriteAllText($State, (ConvertTo-Json -InputObject ([pscustomobject]@{ Started = (Get-Date).ToString('o'); Base = $base; Cfgs = $cfgs }) -Depth 4))
& (Join-Path $PSScriptRoot 'offline-status.ps1') | Where-Object { $_ -match '^(OFFLINE|DATASTORE|PLUGIN_MODE)=' }

if ($PrepareOnly) { Write-Output 'READY: start Nucleus, then run tools\nucleus-coop.ps1 -Restore after the game.'; return }

# --- Nucleus ---
$psi = New-Object Diagnostics.ProcessStartInfo
$psi.FileName = Join-Path $NucleusDir 'NucleusCoop.exe'
$psi.Arguments = 'NoRestForTheWickedLocal'          # selects the game (MainForm.OnShown)
$psi.WorkingDirectory = $NucleusDir
$psi.UseShellExecute = $false
$psi.EnvironmentVariables['SteamAppId'] = '1371980'  # inherited by StartGame.exe then by the game; no file created
$nuc = [Diagnostics.Process]::Start($psi)
Write-Output "NUCLEUS_PID=$($nuc.Id)"
Write-Host 'In Nucleus: choose the layout, drag a gamepad onto each area, then Play. At the end, quit each game through its menus, then close Nucleus.' -ForegroundColor Cyan
try { $nuc.WaitForExit() } finally {
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-GameProcess).Count -gt 0 -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 3 }
    try { Invoke-Restore } catch { Write-Host "Settings not restored: $($_.Exception.Message) -> tools\nucleus-coop.ps1 -Restore" -ForegroundColor Yellow }
}
