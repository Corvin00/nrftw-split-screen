# Installs the project's Nucleus handler (T-041, milestone J6) in an existing Nucleus Co-op installation.
#  1. copies nucleus\NoRestForTheWicked.js to <Nucleus>\handlers\ (the ONLY file added to Nucleus), writing in it the path of the
#     game exe (Game.LauncherExe) and the log folder (re-output\runs\nucleus of this project);
#  2. creates the staging folder <project>\tools\bin\nrftw-nucleus-staging\: a 70-byte dummy exe (x64 PE header only, it does not
#     run) and the marker nrftw-nucleus-staging.txt required by Game.ExecutableContext. In Nucleus, the game is added through THIS
#     dummy exe: Nucleus's attribute "unlock" (File.SetAttributes on the whole folder of the registered exe) and its DPI value in
#     the HKCU registry hit this folder, never the game folder (T-041 report, findings 1 to 5). The handler starts the original exe.
# Nothing is written in the game folder, in Settings.ini, in the other Nucleus handlers or in the registry.
# -Remove: removes our handler from Nucleus and the staging folder (also called by tools\uninstall-mod.ps1).
# Usage: tools\install-nucleus-handler.ps1 [-NucleusDir C:\Games\NucleusCoop] [-GameDir <game folder>] [-Remove]
param(
    [string]$NucleusDir = '',        # default: tools\pc-settings.json, else C:\Games\NucleusCoop
    [string]$GameDir = '',
    [switch]$Remove
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\game-files.ps1')      # $GameDir by default
if (-not $GameDir) { $GameDir = $script:GameDir }
if (-not $NucleusDir) { $NucleusDir = $NucleusDirDefault }
$Repo = Split-Path $PSScriptRoot -Parent
$Source = Join-Path $Repo 'nucleus\NoRestForTheWicked.js'
$Staging = Join-Path $PSScriptRoot 'bin\nrftw-nucleus-staging'
$dest = Join-Path $NucleusDir 'handlers\NoRestForTheWicked.js'

if ($Remove) {
    if (Test-Path -LiteralPath $dest) {
        if ((Get-Content -LiteralPath $dest -Raw) -match 'nrftw-local') { Remove-Item -LiteralPath $dest; Write-Output "REMOVED=$dest" }
        else { Write-Output "SKIPPED=$dest (not our handler)" }
    }
    if (Test-Path -LiteralPath $Staging) { Remove-Item -LiteralPath $Staging -Recurse -Force; Write-Output "REMOVED=$Staging" }
    Write-Output 'The folder content\NoRestForTheWickedLocal created by Nucleus can be removed from Nucleus (game menu > Remove) or by hand.'
    return
}

if (-not (Test-Path -LiteralPath (Join-Path $NucleusDir 'NucleusCoop.exe'))) { throw "NucleusCoop.exe not found in $NucleusDir (-NucleusDir)." }
$GameExe = Join-Path $GameDir 'NoRestForTheWicked.exe'
if (-not (Test-Path -LiteralPath $GameExe -PathType Leaf)) { throw "Game exe not found: $GameExe" }
$gameRoot = $GameDir.TrimEnd('\') + '\'
if (([IO.Path]::GetFullPath($NucleusDir).TrimEnd('\') + '\').StartsWith($gameRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Nucleus is inside the game folder: refused.' }

# 1. Handler
$js = [IO.File]::ReadAllText($Source)
foreach ($pair in @(@('(?m)^Game\.LauncherExe = ".*";', ('Game.LauncherExe = "' + $GameExe.Replace('\', '\\') + '";')),
                    @('(?m)^var nrftwLogDir = ".*";', ('var nrftwLogDir = "' + (Join-Path $Repo 're-output\runs\nucleus').Replace('\', '\\') + '";')))) {
    if (-not [regex]::IsMatch($js, $pair[0])) { throw "Line not found in ${Source}: $($pair[0])" }
    $js = [regex]::Replace($js, $pair[0], $pair[1].Replace('$', '$$'))
}
[IO.File]::WriteAllText($dest, $js, (New-Object Text.UTF8Encoding $false))
Write-Output "HANDLER=$dest (LauncherExe = $GameExe)"

# 2. Staging folder. Dummy exe: 'MZ', e_lfanew = 0x40, 'PE\0\0', Machine = 0x8664 (AMD64): all that Nucleus reads.
New-Item -ItemType Directory -Force $Staging | Out-Null
$stub = New-Object byte[] 70
$stub[0] = 0x4D; $stub[1] = 0x5A; $stub[0x3C] = 0x40
$stub[0x40] = 0x50; $stub[0x41] = 0x45; $stub[0x44] = 0x64; $stub[0x45] = 0x86
$stubExe = Join-Path $Staging 'NoRestForTheWicked.exe'
[IO.File]::WriteAllBytes($stubExe, $stub)
[IO.File]::WriteAllLines((Join-Path $Staging 'nrftw-nucleus-staging.txt'), @(
    'Nucleus staging folder of the nrftw-local project (T-041).',
    'The NoRestForTheWicked.exe in this folder is a DUMMY (70 bytes, PE header only): it does not run.',
    'In Nucleus, the game is added with THIS exe; the handler starts the original exe:',
    $GameExe
), (New-Object Text.UTF8Encoding $false))
Write-Output "EXE_TO_ADD_IN_NUCLEUS=$stubExe"
Write-Output 'Session: Play-coop.cmd'
