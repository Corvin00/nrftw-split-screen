# Adds (or removes with -Remove) the game in the Nucleus list: content\userprofile.json, entry NoRestForTheWickedLocal, which points
# to the dummy exe of the staging folder. A dated copy of the file is made before any write; the other games are kept.
param([string]$NucleusDir = '', [switch]$Remove)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\game-files.ps1')
if (-not $NucleusDir) { $NucleusDir = $NucleusDirDefault }
if (Get-Process -Name NucleusCoop -ErrorAction SilentlyContinue) { throw 'Nucleus is open: close it, then try again.' }
$guid = 'NoRestForTheWickedLocal'
$exe = Join-Path $PSScriptRoot 'bin\nrftw-nucleus-staging\NoRestForTheWicked.exe'
$file = Join-Path $NucleusDir 'content\userprofile.json'
$games = @()
if (Test-Path -LiteralPath $file) {
    $j = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $j) { throw "$file is unreadable: nothing is changed." }
    if ($j.Games) { $games = @($j.Games) }
} else {
    if ($Remove) { Write-Output 'NUCLEUS_LIST=missing'; return }
    $j = [pscustomobject]@{ Games = @() }
}
$mine = @($games | Where-Object { $_.GameGuid -eq $guid })
if (-not $Remove -and $mine.Count -eq 1 -and $mine[0].ExePath -eq $exe) { Write-Output 'NUCLEUS_LIST=already up to date'; return }
if ($Remove -and $mine.Count -eq 0) { Write-Output 'NUCLEUS_LIST=game already removed'; return }
$list = @($games | Where-Object { $_.GameGuid -ne $guid })
if (-not $Remove) { $list += [pscustomobject]@{ GameGuid = $guid; ExePath = $exe } }
if (Test-Path -LiteralPath $file) {
    $bk = "$file.nrftw-" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.bak'
    Copy-Item -LiteralPath $file -Destination $bk
    Write-Output "NUCLEUS_LIST_COPY=$bk"
} else { New-Item -ItemType Directory -Force (Split-Path $file -Parent) | Out-Null }
$j | Add-Member -NotePropertyName Games -NotePropertyValue ([object[]]$list) -Force
[IO.File]::WriteAllText($file, (ConvertTo-Json -InputObject $j -Depth 20), (New-Object Text.UTF8Encoding $false))
Write-Output "NUCLEUS_LIST=$(if ($Remove) { 'game removed' } else { 'game added' }) ($($list.Count) game(s))"
