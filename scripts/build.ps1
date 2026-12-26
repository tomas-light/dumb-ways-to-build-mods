param(
    [string]$BepInExDir,
    [switch]$Lab,
    [switch]$Full
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
if (!$BepInExDir) { $BepInExDir = "$root\.runtime\be\BepInEx" }
$BepInExDir = (Resolve-Path -LiteralPath $BepInExDir).Path
if (!(Test-Path -LiteralPath "$BepInExDir\interop\FS.Build.dll")) { throw 'Run the game with BepInEx once before building.' }
$env:DOTNET_CLI_HOME = "$root\.cache\dotnet"
$env:NUGET_PACKAGES = "$root\.cache\packages"
$env:NUGET_HTTP_CACHE_PATH = "$root\.cache\nuget-http"
$env:NUGET_SCRATCH = "$root\.cache\nuget-temp"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$mode = if ($Lab) { 'Lab' } else { 'Release' }
& dotnet build "$root\src\Mod" -c $mode "-p:BepInExDir=$BepInExDir" -p:UseSharedCompilation=false -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw "Build failed ($mode)" }
if ($Lab) { return }
& "$PSScriptRoot\package.ps1" -Full:$Full
