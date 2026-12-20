# Installs the local co-op mod on a PC (portable version). Safe to run again: steps already done are skipped.
#  1. finds the game and Nucleus Co-op, checks the game version, and stores the locations in tools\pc-settings.json;
#  2. BepInEx (mod loader): downloaded from builds.bepinex.dev if needed, SHA256 checked, then added to the game
#     (install-bepinex.ps1: additions only, no original file is modified);
#  3. plugin, Nucleus handler and game entry in the Nucleus list (userprofile.json is copied first);
#     Source version (no DLL yet): the plugin is skipped, Rebuild.cmd builds and installs it after the first game start;
#  4. empty co-op save folders inst1 and inst2.
# No Steam bypass: each PC needs the game bought and installed, and Steam running.
# Usage: tools\install-portable.ps1 [-GameDir <folder>] [-NucleusDir <folder>] [-BepInExZip <zip already downloaded>]
param(
    [string]$GameDir = '',
    [string]$NucleusDir = '',
    [string]$BepInExZip = ''
)
$ErrorActionPreference = 'Stop'
$gameArg = $GameDir
. (Join-Path $PSScriptRoot 'lib\offline.ps1')
$BepUrl = 'https://builds.bepinex.dev/projects/bepinex_be/794/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.794%2B54792c7.zip'
$BepSha = '0DB23E255F957D8C8E1EB5FA4C3A02487B14B9440EB2864ABF30E9EC76CA1F60'
function Step([string]$t) { Write-Host ''; Write-Host "== $t" -ForegroundColor Cyan }
function Ask([string]$q) { (Read-Host $q).Trim().Trim('"') }

if (Get-Process -Name NucleusCoop -ErrorAction SilentlyContinue) { throw 'Nucleus is open: close it, then try again.' }
Assert-GameNotRunning

Step '1. Locations'
$game = if ($gameArg) { $gameArg } else { $script:GameDir }
while (-not (Test-Path -LiteralPath (Join-Path $game 'GameAssembly.dll'))) {
    if ($gameArg) { throw "Game not found in $game." }
    Write-Host "Game not found in $game."
    $game = Ask 'Game folder (Steam > right click on the game > Manage > Browse local files), empty to stop'
    if (-not $game) { throw 'Installation stopped: unknown game folder.' }
}
$script:GameDir = [IO.Path]::GetFullPath($game).TrimEnd('\')
$build = Get-GameBuildId
if ($build -ne $ExpectedBuildId) { throw "Unsupported game version (buildid '$build' instead of $ExpectedBuildId). Nothing was installed." }
$nuc = $NucleusDir
if (-not $nuc) {
    $cands = @($NucleusDirDefault)
    foreach ($d in [IO.DriveInfo]::GetDrives() | Where-Object { $_.DriveType -eq 'Fixed' -and $_.IsReady }) {
        $cands += Join-Path $d.Name 'Games\NucleusCoop'; $cands += Join-Path $d.Name 'NucleusCoop'
    }
    $cands += 'Desktop', 'Documents', 'Downloads' | ForEach-Object { Join-Path $env:USERPROFILE "$_\NucleusCoop" }
    $nuc = $cands | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'NucleusCoop.exe') } | Select-Object -First 1
}
while (-not $nuc -or -not (Test-Path -LiteralPath (Join-Path $nuc 'NucleusCoop.exe'))) {
    if ($NucleusDir) { throw "NucleusCoop.exe not found in $NucleusDir." }
    $nuc = Ask 'Nucleus Co-op folder (the one that contains NucleusCoop.exe), empty to stop'
    if (-not $nuc) { throw 'Installation stopped: Nucleus Co-op is required.' }
}
$nuc = [IO.Path]::GetFullPath($nuc).TrimEnd('\')
Write-Host "Game    : $GameDir"
Write-Host "Nucleus : $nuc"
[IO.File]::WriteAllText($PcSettingsFile, (ConvertTo-Json ([ordered]@{ GameDir = $GameDir; NucleusDir = $nuc })), (New-Object Text.UTF8Encoding $true))

Step '2. BepInEx'
if ((Test-Path -LiteralPath (Join-Path $GameDir 'BepInEx\core\BepInEx.Unity.IL2CPP.dll')) -and (Test-Path -LiteralPath (Join-Path $GameDir 'winhttp.dll'))) {
    Write-Host 'Already installed.'
} else {
    $zip = $BepInExZip
    if (-not $zip) {
        $dl = Join-Path $PSScriptRoot 'bin\_downloads'
        New-Item -ItemType Directory -Force $dl | Out-Null
        $zip = Join-Path $dl 'BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.794.zip'
        if (-not (Test-Path -LiteralPath $zip) -or (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $BepSha) {
            Write-Host 'Downloading (about 40 MB) from builds.bepinex.dev...'
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
            $ProgressPreference = 'SilentlyContinue'
            Invoke-WebRequest -UseBasicParsing -Uri $BepUrl -OutFile $zip
        }
    }
    $h = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
    if ($h -ne $BepSha) { throw "Unexpected BepInEx hash ($h): file refused." }
    & (Join-Path $PSScriptRoot 'install-bepinex.ps1') -Zip $zip
}

Step '3. Mod and Nucleus'
$hasDll = Test-Path -LiteralPath (Join-Path $RepoDir 'mod\NrftwLocal\bin\Release\NrftwLocal.dll')
if ($hasDll) { & (Join-Path $PSScriptRoot 'deploy-mod.ps1') } else { Write-Host 'Source version: the plugin is not built yet, skipped for now.' -ForegroundColor Yellow }
& (Join-Path $PSScriptRoot 'install-nucleus-handler.ps1') -NucleusDir $nuc -GameDir $GameDir
& (Join-Path $PSScriptRoot 'nucleus-profile.ps1') -NucleusDir $nuc

Step '4. Co-op saves'
if (-not (Test-Path -LiteralPath $DefaultLocalLow)) { New-Item -ItemType Directory -Force $DefaultLocalLow | Out-Null }
foreach ($n in 1, 2) {
    $d = Join-Path $DefaultLocalLow "NrftwLocal-Instances\inst$n"
    if (Test-Path -LiteralPath $d) { Write-Host "Already there, unchanged: $d" } else { New-Item -ItemType Directory -Force $d | Out-Null; Write-Host "Created: $d" }
}

Write-Host ''
Write-Host 'INSTALLATION COMPLETE.' -ForegroundColor Green
if (-not $hasDll) {
    Write-Host 'Next steps (source version), see docs\en\BUILDING.md:' -ForegroundColor Yellow
    Write-Host '  1. Start the game ONCE, alone, through Steam. Wait for the main menu (several minutes), then quit: BepInEx generates the files the build needs.' -ForegroundColor Yellow
    Write-Host '  2. Run Rebuild.cmd: it builds the plugin and installs it.' -ForegroundColor Yellow
    Write-Host '  3. Start the game once more up to the main menu, quit, then run Create-characters.cmd.' -ForegroundColor Yellow
} elseif (-not (Test-PluginInstalled)) {
    Write-Host 'One more step: start the game ONCE, alone, through Steam. The first start takes several minutes (the mod loader is getting ready).' -ForegroundColor Yellow
    Write-Host 'Wait for the main menu, quit the game, then run Create-characters.cmd.' -ForegroundColor Yellow
} else { Write-Host 'Run Create-characters.cmd, then Play-coop.cmd.' }
