param([int]$Seconds = 50, [switch]$GuestPeer)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$folder = Join-Path $root ('artifacts/be-test-' + (Get-Date -Format yyyyMMdd-HHmmss))
New-Item -ItemType Directory -Path $folder | Out-Null
Write-Output $folder
$clients = @()
$dirs = @{ game = "$root/.runtime/be"; guest = "$root/.runtime/be-guest" }
try {
    $env:DWTB_LAB = $folder
    $env:DWTB_GUEST_PEER = if ($GuestPeer) { '1' } else { '0' }
    foreach ($name in 'game','guest') {
        $dir = $dirs[$name]
        if ((Get-Content -LiteralPath "$dir/steam_appid.txt" -Raw).Trim() -ne '4412320' -or
            (Get-Content -LiteralPath "$dir/Dumb Ways to Build_Data/app.info" -First 1) -notlike 'DWTB Mod Lab BepInEx*') {
            throw "Invalid test installation: $dir"
        }
        Copy-Item -LiteralPath "$root/src/Mod/bin/Lab/net6.0/BuildTogether.dll" -Destination "$dir/BepInEx/plugins/BuildTogether" -Force
        $env:DWTB_SLOT = [string]($clients.Count + 1)
        $argsList = "-batchmode -nographics -noaudio -logFile `"$folder/$name.log`""
        $clients += Start-Process -FilePath "$dir/Dumb Ways to Build.exe" -ArgumentList $argsList -WindowStyle Hidden -WorkingDirectory $dir -PassThru
    }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $Seconds) {
        Start-Sleep -Milliseconds 300
        if ((Test-Path "$folder/1.error") -or (Test-Path "$folder/2.error")) { throw 'Client test error' }
        if ($clients[0].HasExited -or $clients[1].HasExited) { throw 'A client exited' }
        if ((Test-Path "$folder/1.ok") -and (Test-Path "$folder/2.ok")) { break }
    }
} finally {
    Set-Content -LiteralPath "$folder/stop" -Value 'stop'
    foreach ($p in $clients) {
        if (!$p.WaitForExit(2500)) { $p.Kill(); $p.WaitForExit() }
    }
    foreach ($name in 'game','guest') {
        Copy-Item -LiteralPath "$($dirs[$name])/BepInEx/LogOutput.log" -Destination "$folder/$name-loader.log"
        Get-Content -LiteralPath "$folder/$name-loader.log" | Select-String 'Build Together|Build_Together|Exception|Error' | Select-Object -Last 8
    }
    Remove-Item Env:DWTB_LAB, Env:DWTB_SLOT, Env:DWTB_GUEST_PEER -ErrorAction SilentlyContinue
}
if (!(Test-Path "$folder/1.ok") -or !(Test-Path "$folder/2.ok")) { throw 'Test did not complete' }

if ((Get-Content "$folder/1.ok") -ne (Get-Content "$folder/2.ok")) { throw "Clients in different levels" }
Get-Content "$folder/game-loader.log","$folder/guest-loader.log" | Select-String "Level LVL_|Steam guest packets"
