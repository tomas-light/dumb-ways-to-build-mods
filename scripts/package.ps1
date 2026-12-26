param([switch]$Full)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$outDir = "$root\artifacts"
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$plugin = "$root\src\Mod\bin\Release\net6.0\BuildTogether.dll"
$prefix = 'BepInEx/plugins/BuildTogether'
$loader = "$root\.cache\BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.794+54792c7.zip"
$unity = "$root\.cache\6000.3.13.zip"

Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
function Add-BuildFile([string]$Source, [string]$EntryName) {
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $Source, $EntryName) | Out-Null
}

function Write-BuildArchive([string]$Kind) {
    $file = "$outDir\BuildTogether-0.2.0-$Kind.zip"
    $temp = Join-Path $stage (Split-Path -Leaf $file)
    $archive = [IO.Compression.ZipFile]::Open($temp, 'Create')
    try {
        Add-BuildFile $plugin "$prefix/BuildTogether.dll"
        Add-BuildFile "$root\README.md" "$prefix/README.md"
        if ($Kind -eq 'Full') {
            $source = [IO.Compression.ZipFile]::OpenRead($loader)
            try {
                foreach ($item in $source.Entries) {
                    $path = $item.FullName
                    if (!$item.Name) { continue }
                    if ($path -match '(^/|\\|:|\.\.|[.](exe|bat|cmd|vbs|ps1|msi|com|scr|lnk)$)' -or
                        $path -notmatch '^(BepInEx/core/[^/]+|dotnet/[^/]+|winhttp\.dll|doorstop_config\.ini|\.doorstop_version|changelog\.txt)$') {
                        throw "Unexpected loader path: $path"
                    }
                    if ($path -eq 'changelog.txt') { $path = 'BepInEx/loader-changelog.md' }
                    $entry = $archive.CreateEntry($path)
                    $inputStream = $item.Open()
                    $outputStream = $entry.Open()
                    try { $inputStream.CopyTo($outputStream) }
                    finally { $outputStream.Dispose(); $inputStream.Dispose() }
                }
            } finally { $source.Dispose() }
            Add-BuildFile $unity 'BepInEx/unity-libs/6000.3.13.zip'
            Add-BuildFile "$root\scripts\BepInEx.cfg" 'BepInEx/config/BepInEx.cfg'
            Add-BuildFile "$root\.cache\BepInEx.LICENSE" 'BepInEx/LICENSE-BepInEx.md'
            Add-BuildFile "$root\DEPENDENCIES.md" 'BepInEx/DEPENDENCIES.md'
        }
    } finally { $archive.Dispose() }
    $hash = (Get-FileHash -LiteralPath $temp).Hash
    "$hash  $(Split-Path -Leaf $file)"
}
if ($Full) {
    if ((Get-FileHash -LiteralPath $loader).Hash -ne '0DB23E255F957D8C8E1EB5FA4C3A02487B14B9440EB2864ABF30E9EC76CA1F60') { throw 'BepInEx archive hash mismatch.' }
    if ((Get-FileHash -LiteralPath $unity).Hash -ne 'AA2C444EED3CC93E3A9AB7054ADE90340AAB59EE8413D52EF7585D39824DE322') { throw 'Unity libraries hash mismatch.' }
}

# Finish generating both packages and the manifest before replacing any release file.
$stage = Join-Path $outDir ([guid]::NewGuid().ToString('N'))
$manifest = 'BuildTogether-0.2.0-SHA256.md'
$fullName = 'BuildTogether-0.2.0-Full.zip'
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $digests = @(Write-BuildArchive 'Plugin')
    $names = @('BuildTogether-0.2.0-Plugin.zip')
    if ($Full) {
        $digests += Write-BuildArchive 'Full'
        $names += $fullName
    } elseif ((Test-Path -LiteralPath "$outDir\$manifest") -and (Test-Path -LiteralPath "$outDir\$fullName")) {
        # Keep the previous Full digest only when both archives are unchanged.
        $previous = Get-Content -LiteralPath "$outDir\$manifest"
        $line = "$((Get-FileHash -LiteralPath "$outDir\$fullName").Hash)  $fullName"
        if ($previous -contains $digests[0] -and $previous -contains $line) { $digests += $line }
    }
    $digests += "$((Get-FileHash -LiteralPath $plugin).Hash)  $prefix/BuildTogether.dll"
    @(
        '# Build Together 0.2.0'
        ''
        '## SHA-256'
        ''
        '```text'
        $digests
        '```'
    ) | Set-Content -LiteralPath "$stage\$manifest" -Encoding ascii
    $published = @()
    try {
        foreach ($name in ($names + $manifest)) {
            $target = "$outDir\$name"
            if (Test-Path -LiteralPath $target -PathType Leaf) {
                [IO.File]::Replace("$stage\$name", $target, "$stage\$name.bak")
            } else {
                [IO.File]::Move("$stage\$name", $target)
            }
            $published += $name
        }
    } catch {
        foreach ($name in $published) {
            if (Test-Path -LiteralPath "$stage\$name.bak") {
                [IO.File]::Replace("$stage\$name.bak", "$outDir\$name", "$stage\$name")
            } else {
                [IO.File]::Delete("$outDir\$name")
            }
        }
        throw
    }
    foreach ($name in $published) { [IO.File]::Delete("$stage\$name.bak") }
    $digests
} finally {
    foreach ($name in @("BuildTogether-0.2.0-Plugin.zip", $fullName, $manifest)) { [IO.File]::Delete("$stage\$name") }
    if (!(Get-ChildItem -LiteralPath $stage -Force)) { [IO.Directory]::Delete($stage) }
}
