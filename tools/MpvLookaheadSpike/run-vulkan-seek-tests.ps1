param(
    [string]$Worker = "tools\Aes67GpuStreamWorker\bin\Release\net10.0\Aes67GpuStreamWorker.exe",
    [string]$Mpv = "R:\Temp\mpv-spike\build-custom\mpv.exe",
    [string]$File = "R:\Temp\mpv-spike\media\mimo16_1080p_45s.mkv",
    [string]$OutDir = "tools\MpvLookaheadSpike\results-vk-seek"
)
$ErrorActionPreference = "Stop"
$probe = "tools\MpvLookaheadSpike\bin\Release\net10.0\MpvLookaheadSpike.exe"
$ucrt = "C:\Users\ModerRAS\scoop\apps\msys2\current\ucrt64\bin"
$usr = "C:\Users\ModerRAS\scoop\apps\msys2\current\usr\bin"
$env:PATH = "$ucrt;$usr;$env:PATH"
$env:MPV_LOOKAHEAD_H = "30"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
function Invoke-Probe([string]$Name, [int]$Duration, [string[]]$Extra) {
    Write-Output "=== START $Name ==="
    $cliArgs = @("probe", "--mpv", $Mpv, "--file", $File, "--out", (Join-Path $OutDir $Name),
        "--buffer", "200", "--duration", $Duration, "--gpu-worker", $Worker,
        "--gpu-p", "32768", "--gpu-q", "4", "--gpu-length", "625001", "--gpu-taps", "dense") + $Extra
    & $probe @cliArgs
    if ($LASTEXITCODE -ne 0) { throw "probe $Name failed" }
    Write-Output "=== DONE $Name ==="
}
# 0 -> 25 -> 0 -> 25 while playing. Times are probe wall-clock milliseconds after startup;
# deliberately > 4 s so each seek is accepted after mpv has started audio playback.
Invoke-Probe "seek_roundtrip_play_0_25_0_25" 18 @(
    "--seek-at", "4.8", "--seek-to", "25",
    "--seek2-at", "8.2", "--seek2-to", "0",
    "--seek3-at", "11.6", "--seek3-to", "25")
# Pause during playback, seek while paused, let worker prefill/generate while paused,
# then resume: resumed audio must start from the new target rather than pre-pause PCM.
Invoke-Probe "seek_paused_to25_resume" 12 @(
    "--pause-at", "4.8", "--pause-for", "3.2",
    "--seek-at", "5.5", "--seek-to", "25")
Write-Output "SEEK_TESTS_DONE"
