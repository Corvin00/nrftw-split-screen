# Copies the built plugin (NrftwLocal.dll and its .pdb files) to <game>\BepInEx\plugins\NrftwLocal\.
# Requires BepInEx installed (tools\install-bepinex.ps1) and the plugin built:
#   tools\bin\dotnet\dotnet.exe build mod\NrftwLocal -c Release
# Usage: tools\deploy-mod.ps1
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\game-files.ps1')

Assert-GameNotRunning
Assert-GameDir

$core = Join-Path $GameDir 'BepInEx\core\BepInEx.Unity.IL2CPP.dll'
if (-not (Test-Path -LiteralPath $core) -or -not (Test-Path -LiteralPath (Join-Path $GameDir 'winhttp.dll'))) {
    throw "BepInEx is not installed in $GameDir (BepInEx\core or winhttp.dll missing). Run Install.cmd."
}

$binDir = Join-Path $RepoDir 'mod\NrftwLocal\bin\Release'
$dll = $null
if (Test-Path -LiteralPath $binDir) {
    $dll = Get-ChildItem -LiteralPath $binDir -Recurse -File -Filter 'NrftwLocal.dll' |
           Sort-Object LastWriteTime -Descending | Select-Object -First 1
}
if (-not $dll) {
    throw "NrftwLocal.dll not found under $binDir. Run Rebuild.cmd."
}

$dest = Join-Path $GameDir 'BepInEx\plugins\NrftwLocal'
New-Item -ItemType Directory -Force -Path $dest | Out-Null
$files = @($dll) + @(Get-ChildItem -LiteralPath $dll.DirectoryName -File -Filter 'NrftwLocal*.pdb')
foreach ($f in $files) {
    Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $dest $f.Name) -Force
    Write-Host "Copied: $($f.FullName) -> $dest\$($f.Name)"
}
$h = (Get-FileHash -LiteralPath (Join-Path $dest $dll.Name) -Algorithm SHA256).Hash
Write-Host "Plugin deployed ($($dll.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss')), sha256 $h)."
# Unity 6000.3+ (experimental build): ensure UnityLogListening = false in BepInEx.cfg so chainloader succeeds.
$bepCfg = Join-Path $GameDir 'BepInEx\config\BepInEx.cfg'
if (Test-Path -LiteralPath $bepCfg -PathType Leaf) {
    $bt = [IO.File]::ReadAllText($bepCfg)
    $bt2 = [regex]::Replace($bt, '(?s)(\[Logging\](?:(?!\n\[).)*?\nUnityLogListening\s*=\s*)true', '${1}false')
    if ($bt2 -ne $bt) {
        [IO.File]::WriteAllText($bepCfg, $bt2, (New-Object Text.UTF8Encoding $false))
        Write-Host 'Updated BepInEx.cfg: UnityLogListening = false (required for Unity 6000.3+).'
    }
}
