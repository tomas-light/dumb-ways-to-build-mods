param([switch]$Full)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
function Get-StreamDigest([IO.Stream]$Stream) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($Stream)).Replace('-','') }
    finally { $sha.Dispose(); $Stream.Dispose() }
}
$expected = @{}
$prefix = 'BepInEx/plugins/BuildTogether'
$expected["$prefix/BuildTogether.dll"] = (Get-FileHash "$root/src/Mod/bin/Release/net6.0/BuildTogether.dll").Hash
$expected["$prefix/README.md"] = (Get-FileHash "$root/README.md").Hash
$kind = 'Plugin'
if ($Full) {
    $kind = 'Full'
    $source = [IO.Compression.ZipFile]::OpenRead("$root/.cache/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.794+54792c7.zip")
    try {
        foreach ($item in $source.Entries) {
            if (!$item.Name) { continue }
            $name = $item.FullName
            if ($name -eq 'changelog.txt') { $name = 'BepInEx/loader-changelog.md' }
            $expected.Add($name, (Get-StreamDigest $item.Open()))
        }
    } finally { $source.Dispose() }
    $expected['BepInEx/config/BepInEx.cfg'] = (Get-FileHash "$root/scripts/BepInEx.cfg").Hash
    $expected['BepInEx/DEPENDENCIES.md'] = (Get-FileHash "$root/DEPENDENCIES.md").Hash
    $expected['BepInEx/LICENSE-BepInEx.md'] = (Get-FileHash "$root/.cache/BepInEx.LICENSE").Hash
    $expected['BepInEx/unity-libs/6000.3.13.zip'] = 'AA2C444EED3CC93E3A9AB7054ADE90340AAB59EE8413D52EF7585D39824DE322'
}
$fileName = "BuildTogether-0.2.0-$kind.zip"
$file = "$root/artifacts/$fileName"
$manifest = Get-Content -LiteralPath "$root/artifacts/BuildTogether-0.2.0-SHA256.md"
foreach ($name in $fileName, "$prefix/BuildTogether.dll") {
    $hash = if ($name -eq $fileName) { (Get-FileHash -LiteralPath $file).Hash } else { $expected[$name] }
    $lines = @($manifest | Where-Object { $_.EndsWith("  $name") })
    if ($lines.Count -ne 1 -or $lines[0] -ne "$hash  $name") { throw "Invalid SHA-256 manifest entry for $name" }
}
$zip = [IO.Compression.ZipFile]::OpenRead($file)
try {
    foreach ($item in $zip.Entries) {
        $name = $item.FullName
        if ($name -match '(^/|\\|:|\.\.|[.](exe|bat|cmd|vbs|ps1|msi|com|scr|lnk)$)' -or !$expected.ContainsKey($name)) {
            throw "Unexpected entry $name"
        }
        if ($expected[$name] -ne (Get-StreamDigest $item.Open())) { throw "Different content in $name" }
        $expected.Remove($name)
    }
    if ($expected.Count) { throw "Missing entries: $($expected.Keys)" }
    Write-Output "$kind verified. $($zip.Entries.Count) files."
} finally { $zip.Dispose() }
