# Checks a local co-op session (Nucleus or launch-instances.ps1) from its logs, without modifying anything (T-041).
#  1. finds the logs of each instance: BepInEx\LogOutput*.log of the game (one instance per file, recognized by "M6 instance N")
#     and the Player.log files (-logFile, by default re-output\runs\nucleus\inst<N>-Player.log), then copies them to re-output\runs\<date>-nucleus\;
#  2. prints a verdict per instance: plugin and version, instance and effective DataStore (M6), offline, role, co-op channel, remote player
#     added (OnPlayerAdded), InGame, last relay summary (Moon checksums between actors and mismatches, saves OK and incomplete, peers
#     refused), clean departure, save exceptions and "Critical";
#  3. if the game is running: 0 TCP connection outside loopback; then compares the user's saves with the last prelaunch backup
#     (tools\compare-saves.ps1);
#  4. ends with RESULT=OK, or RESULT=FAILED with the first cause.
# Usage: tools\coop-check.ps1 [-LogFiles <LogOutput...>] [-PlayerLogDir <folder>] [-NoCopy] [-NoSavesCompare]
param(
    [string[]]$LogFiles = @(),
    [string]$PlayerLogDir = '',
    [switch]$NoCopy,
    [switch]$NoSavesCompare
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\offline.ps1')       # $GameDir, Get-GameProcess
$Repo = Split-Path $PSScriptRoot -Parent
if (-not $PlayerLogDir) { $PlayerLogDir = Join-Path $Repo 're-output\runs\nucleus' }
if ($LogFiles.Count -eq 0) {
    $LogFiles = @(Get-ChildItem (Join-Path $GameDir 'BepInEx') -Filter 'LogOutput*.log' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
}
$causes = New-Object System.Collections.Generic.List[string]
function Fail([string]$c) { $script:causes.Add($c); Write-Output "   FAILED $c" }
function Good([string]$c) { Write-Output "   OK     $c" }
function Last([string[]]$lines, [string]$pat) { $m = @($lines | Where-Object { $_ -match $pat }); if ($m.Count) { return $m[-1] } else { return $null } }

$inst = @{}
foreach ($f in $LogFiles) {
    if (-not (Test-Path -LiteralPath $f)) { continue }
    $lines = [IO.File]::ReadAllLines($f)
    $m = Last $lines 'M6 instance (\d+): effective DataStorePath'
    if (-not $m) { Write-Output "SKIPPED $f (no 'M6 instance N': not a numbered instance)"; continue }
    [void]($m -match 'M6 instance (\d+)'); $inst[[int]$Matches[1]] = [pscustomobject]@{ File = $f; Lines = $lines }
}
if ($inst.Count -eq 0) { Write-Output 'RESULT=FAILED no instance log found (LogOutput*.log with ''M6 instance N'')'; exit 1 }
if (-not $NoCopy) {
    $out = Join-Path $Repo ("re-output\runs\{0}-nucleus" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Force $out | Out-Null
}

foreach ($n in ($inst.Keys | Sort-Object)) {
    $L = $inst[$n].Lines
    $plog = Join-Path $PlayerLogDir "inst$n-Player.log"
    Write-Output "INSTANCE $n  ($($inst[$n].File))"
    if (-not $NoCopy) {
        Copy-Item -LiteralPath $inst[$n].File -Destination (Join-Path $out "inst$n-LogOutput.log")
        if (Test-Path -LiteralPath $plog) { Copy-Item -LiteralPath $plog -Destination (Join-Path $out "inst$n-Player.log") }
    }
    $v = Last $L 'loaded v(\S+)'; if ($v -and $v -match 'loaded v(\S+) mode=(\S+)') { Good "plugin v$($Matches[1]) mode=$($Matches[2])" } else { Fail "instance ${n}: plugin not loaded" }
    if ($Matches[2] -eq 'Off') { Fail "instance ${n}: Mode=Off (co-op needs Log or Local)" }
    $ds = Last $L 'M6 instance \d+: effective DataStorePath = (.+)$'; [void]($ds -match 'DataStorePath = (.+)$'); Good "effective DataStore: $($Matches[1])"
    if ($L -match 'M6 REFUSED') { Fail "instance ${n}: $((Last $L 'M6 REFUSED') -replace '^.*M6 REFUSED','M6 REFUSED')" }
    if (Last $L 'ForceOfflineMode=True') { Good 'offline (ForceOfflineMode=True)' } else { Fail "instance ${n}: ForceOfflineMode=True missing from the log" }
    $cfgd = Last $L 'coop configured: instance \d+, host=(True|False)'
    if (-not $cfgd) { Fail "instance ${n}: co-op not configured ($((Last $L 'coop inactive') -replace '^.*coop inactive','coop inactive'))"; continue }
    $isHost = $cfgd -match 'host=True'
    Good ("role: " + $(if ($isHost) { 'relay host (127.0.0.1:47015)' } else { 'client' }))
    if ($isHost) { if (Last $L 'relay listening') { Good 'relay listening' } else { Fail "instance ${n}: relay not started" } }
    if (Last $L 'coop channel opened') { Good 'co-op channel open' } elseif ($isHost -and (Last $L 'coop relay .*actor=1')) { Good 'co-op channel open (relay actor 1)' } else { Fail "instance ${n}: co-op channel never opened" }
    $pa = @($L | Where-Object { $_ -match 'OnPlayerAdded slot=' })
    if ($pa.Count) { Good "OnPlayerAdded: $($pa.Count) time(s) (last: $(($pa[-1] -replace '^.*OnPlayerAdded ','')))" } else { Fail "instance ${n}: no OnPlayerAdded (the other player never arrived)" }
    if (Last $L '(-> InGame|stage .* InGame|SessionViewBinding.State=Bound)') { Good 'InGame reached' } else { Fail "instance ${n}: InGame never reached" }
    $r = Last $L 'coop relay summary'
    if ($isHost) {
        if (-not $r) { Fail "instance ${n}: no relay summary" }
        else {
            $cmp = if ($r -match 'Moon checksum comparisons between actors=(\d+)') { [int]$Matches[1] } else { 0 }
            $mismatches = @([regex]::Matches($r, 'mismatches (\d+)') | ForEach-Object { [int]$_.Groups[1].Value } | Where-Object { $_ -gt 0 })
            $ok = if ($r -match 'saves OK=(\d+) incomplete=(\d+)') { "$($Matches[1]) OK, $($Matches[2]) incomplete" } else { '?' }
            $inc = if ($r -match 'incomplete=(\d+)') { [int]$Matches[1] } else { 0 }
            $ref = if ($r -match 'peers refused=(\d+)') { [int]$Matches[1] } else { 0 }
            Write-Output "   INFO   relay: Moon checksum comparisons between actors=$cmp; saves $ok; peers refused=$ref"
            $desync = @($L | Where-Object { $_ -match 'mismatches [1-9]|TickChecksumError|OnProtocolChecksumError' -and $_ -notmatch 'hook ' })
            if ($desync.Count) { Fail "instance ${n}: checksum mismatch ($($desync.Count) lines, e.g. $((($desync[0]) -replace '^.*NrftwLocal\] ','').Substring(0, [Math]::Min(120, ($desync[0] -replace '^.*NrftwLocal\] ','').Length))))" } else { Good 'Checksum: 0 mismatches' }
            if ($cmp -eq 0) { Fail "instance ${n}: no Moon checksum comparison between actors (only one player?)" }
            if ($inc -gt 0) { Fail "instance ${n}: $inc incomplete co-op save(s)" }
            if ($ref -gt 0) { Fail "instance ${n}: $ref peer(s) refused by the relay" }
        }
    }
    $bil = Last $L 'coop save summary'; if ($bil) { Write-Output "   INFO   $($bil -replace '^.*coop save summary: ','saves: ')" }
    if ($bil -match 'realm errors=([1-9]\d*)') { Fail "instance ${n}: $($Matches[1]) realm write error(s)" }
    if (Last $L 'coop channel closed') { Good "clean departure ($((Last $L 'coop channel closed') -replace '^.*coop channel closed ',''))" }
    elseif ((Get-GameProcess).Count -gt 0) { Write-Output '   INFO   departure: the game is still running' }
    else { Fail "instance ${n}: no clean departure (channel not closed: was the game force-closed?)" }
    $exc = @($L | Where-Object { $_ -match '\[(Error|Fatal)' -and $_ -match '(?i)save|cerimal' })
    $crit = 0; $pexc = 0; $grid = 0
    if (Test-Path -LiteralPath $plog) {
        $P = [IO.File]::ReadAllLines($plog)
        $crit = @($P | Where-Object { $_ -match 'Critical failure' }).Count
        $pexc = @($P | Where-Object { $_ -match 'Exception' -and $_ -match '(?i)save|cerimal' -and $_ -notmatch 'GatherRenameStepsForBackups|FileNotFoundException' }).Count
        $grid = @($P | Where-Object { $_ -match 'lastBlockOffset \+ count|HashGrid2D::AddBounds' }).Count   # T-047
    } else { Write-Output "   INFO   Player.log missing: $plog" }
    if ($exc.Count + $pexc -gt 0) { Fail "instance ${n}: $($exc.Count + $pexc) save exception(s)" } else { Good 'no save exception' }
    if ($grid -gt 0) { Fail "instance ${n}: the game's physics grid is full ($grid errors): risk of a crash, restart the session" }
    if ($crit -gt 0) { Fail "instance ${n}: $crit 'Critical failure' in Player.log" }
}

# 3. Network (if the game is running) and the user's saves
$procs = Get-GameProcess
if ($procs.Count -gt 0) {
    $out2 = @(foreach ($p in $procs) { Get-NetTCPConnection -OwningProcess $p.Id -ErrorAction SilentlyContinue |
        Where-Object { $_.RemoteAddress -notlike '127.*' -and $_.RemoteAddress -notin '::1', '0.0.0.0', '::' } })
    if ($out2.Count) { Fail "$($out2.Count) TCP connection(s) outside loopback (e.g. $($out2[0].RemoteAddress):$($out2[0].RemotePort))" } else { Write-Output "NETWORK OK: 0 TCP connections outside loopback ($($procs.Count) game processes)" }
} else { Write-Output 'NETWORK: game closed, not checked' }
if (-not $NoSavesCompare) {
    $c = & (Join-Path $PSScriptRoot 'compare-saves.ps1')
    $last = $c | Select-Object -Last 1
    Write-Output "USUAL_SAVES: $last"
    if ($last -notmatch 'DIFFERENCES=0$') { Fail "usual saves changed: $(($c | Select-Object -First 3) -join '; ')" }
}
if (-not $NoCopy) { Write-Output "LOGS_COPIED=$out" }
if ($causes.Count -eq 0) { Write-Output 'RESULT=OK'; exit 0 }
Write-Output "RESULT=FAILED $($causes[0])"; exit 1
