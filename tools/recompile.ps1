# Rebuilds mod\NrftwLocal\bin\Release\NrftwLocal.dll from the sources in mod\NrftwLocal, then installs it if the game is closed.
#  - NrftwLocal.dll is the only binary of the project: everything else is readable text (.cmd, .ps1, .js).
#  - The compiler is Microsoft's .NET 8 SDK: the one in tools\bin\dotnet, else the one on the PC, else downloaded after consent
#    (SHA512 published by Microsoft is checked). Nothing is written outside this folder, except the plugin in the game.
#  - The references come from <game>\BepInEx: the game must have been started once with BepInEx.
#  - The DLL as shipped is kept in mod\NrftwLocal\shipped\.
# Usage: tools\recompile.ps1 [-NoInstall] [-AcceptDownload] [-SdkZip <zip already downloaded>]
param([switch]$NoInstall, [switch]$AcceptDownload, [string]$SdkZip = '')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\game-files.ps1')
$SdkUrl = 'https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.428/dotnet-sdk-8.0.428-win-x64.zip'
$SdkSha = 'cce1dc5cfb2c5b73ddd9d3658f6009deb85be3a58dbec44a6dfe3910bb32b044ad2fc6bb28c77aded70c73270a204d207fe790dcb82ffca6c7b42c1335b51c21'
$bin = Join-Path $PSScriptRoot 'bin'
$proj = Join-Path $RepoDir 'mod\NrftwLocal'
$dll = Join-Path $proj 'bin\Release\NrftwLocal.dll'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'; $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:NUGET_PACKAGES = Join-Path $bin 'nuget'; $env:DOTNET_CLI_HOME = Join-Path $bin 'dotnet-home'

Assert-GameDir
if (-not (Test-Path -LiteralPath (Join-Path $GameDir 'BepInEx\core\BepInEx.Unity.IL2CPP.dll'))) { throw "BepInEx is not installed in ${GameDir}: run Install.cmd first." }
if (-not (Test-Path -LiteralPath (Join-Path $GameDir 'BepInEx\interop\__forsaken.dll'))) { throw "The game has not been started with the mod yet: start it once through Steam, wait for the menu, quit, then try again." }
$build = Get-GameBuildId
if ($build -ne $ExpectedBuildId) { Write-Warning "The game is version '$build' and these sources are made for ${ExpectedBuildId}: rebuilding is not enough to adapt them." }

# global.json asks for SDK 8.0.428 or later in the 8.0 series.
function Test-Sdk([string]$exe) {
    if (-not (Test-Path -LiteralPath $exe)) { return $false }
    foreach ($l in & $exe --list-sdks) { if ($l -match '^8\.0\.(\d+) ' -and [int]$Matches[1] -ge 428) { return $true } }
    return $false
}
$dotnet = Join-Path $bin 'dotnet\dotnet.exe'
if (-not (Test-Sdk $dotnet)) {
    $pc = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (-not $SdkZip -and (Test-Sdk $pc)) { $dotnet = $pc }
    else {
        $zip = $SdkZip
        if (-not $zip) {
            if (-not $AcceptDownload) {
                $r = Read-Host 'The Microsoft .NET 8 compiler is missing. Download it into this folder (about 280 MB)? (y/n)'
                if ($r -notmatch '^\s*[oOyY]') { throw 'Rebuild stopped: no compiler.' }
            }
            $zip = Join-Path $bin '_downloads\dotnet-sdk-8.0.428-win-x64.zip'
            New-Item -ItemType Directory -Force (Split-Path $zip -Parent) | Out-Null
            if (-not (Test-Path -LiteralPath $zip) -or (Get-FileHash -LiteralPath $zip -Algorithm SHA512).Hash -ne $SdkSha) {
                Write-Host 'Downloading from builds.dotnet.microsoft.com...'
                [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
                $ProgressPreference = 'SilentlyContinue'
                Invoke-WebRequest -UseBasicParsing -Uri $SdkUrl -OutFile $zip
            }
        }
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA512).Hash -ne $SdkSha) { throw 'Unexpected compiler hash: file refused.' }
        Write-Host 'Extracting the compiler...'
        $dir = Split-Path $dotnet -Parent
        if (Test-Path -LiteralPath $dir) { throw "$dir exists but does not contain the expected SDK: delete this folder, then try again." }
        $part = "$dir.partial"
        if (Test-Path -LiteralPath $part) { Remove-Item -LiteralPath $part -Recurse -Force }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $part)
        Move-Item -LiteralPath $part -Destination $dir
    }
}

$shipped = Join-Path $proj 'shipped\NrftwLocal.dll'
if ((Test-Path -LiteralPath $dll) -and -not (Test-Path -LiteralPath $shipped)) {
    New-Item -ItemType Directory -Force (Split-Path $shipped -Parent) | Out-Null
    Copy-Item -LiteralPath $dll -Destination $shipped
}
Write-Host "Building with $dotnet"
Push-Location $RepoDir   # global.json
try { & $dotnet build $proj -c Release --nologo -v q --no-incremental "-p:GameDir=$GameDir"; $code = $LASTEXITCODE } finally { Pop-Location }
if ($code -ne 0) { throw "The build failed (code $code). The installed mod has not changed." }
$h = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
Write-Host "Built: $dll (sha256 $h)" -ForegroundColor Green
if (Test-Path -LiteralPath $shipped) {
    if ((Get-FileHash -LiteralPath $shipped -Algorithm SHA256).Hash -eq $h) { Write-Host 'Identical to the shipped DLL, byte for byte.' }
    else { Write-Host 'Different from the shipped DLL: normal if the sources were changed, or if BepInEx generated its reference files on another PC.' }
}
if ($NoInstall) { Write-Host 'Not installed (-NoInstall).' }
elseif (Get-Process -Name 'NoRestForTheWicked*' -ErrorAction SilentlyContinue) { Write-Warning 'The game is running: mod built but not installed. Close the game, then run Rebuild.cmd again.' }
else { & (Join-Path $PSScriptRoot 'deploy-mod.ps1') }
