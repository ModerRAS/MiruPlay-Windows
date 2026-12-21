param(
    [string]$Worker = "tools\Aes67GpuStreamWorker\bin\Release\net10.0\Aes67GpuStreamWorker.exe",
    [string]$Mpv = "R:\Temp\mpv-spike\build-custom\mpv.exe",
    [string]$MediaDir = "R:\Temp\mpv-spike\media",
    [string]$OutDir = "tools\MpvLookaheadSpike\results-vk",
    [string]$GpuDevice = "",
    [string]$Aes67Interface = "192.168.63.94"
)
$ErrorActionPreference = "Stop"
$probe = "tools\MpvLookaheadSpike\bin\Release\net10.0\MpvLookaheadSpike.exe"
$ucrt = "C:\Users\ModerRAS\scoop\apps\msys2\current\ucrt64\bin"
$usr = "C:\Users\ModerRAS\scoop\apps\msys2\current\usr\bin"
$env:PATH = "$ucrt;$usr;$env:PATH"
$env:MPV_LOOKAHEAD_H = "30"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
function Invoke-Probe([string]$Name, [string]$File, [int]$Duration, [string]$Taps = "dense", [string[]]$Extra = @(), [string]$Capture = "") {
    $args = @("probe","--mpv",$Mpv,"--file",(Join-Path $MediaDir $File),"--out",(Join-Path $OutDir $Name),"--buffer","200",
        "--duration",$Duration,"--gpu-worker",$Worker,"--gpu-p","32768","--gpu-q","4","--gpu-length","625001","--gpu-taps",$Taps)
    if ($GpuDevice) { $args += @("--gpu-device",$GpuDevice) }
    if ($Capture) { $args += @("--capture",$Capture) }
    $args += $Extra
    & $probe @args
    if ($LASTEXITCODE -ne 0) { throw "probe $Name failed" }
}
# Natural EOF + near-EOF pause. The AO soft buffer stays at 0.2s: the lookahead
# belongs in the upstream node, not in mpv's AO buffer (default probe buffer is 30s).
Invoke-Probe "dense12_h30_near_eof_pause" "mimo16_12s.mkv" 20 -Extra @("--pause-at","10","--pause-for","2")
# Sustained full-file playback (45s, real 1080p H.264), pause/resume, keyframe and non-keyframe seeks.
Invoke-Probe "dense45_1080_h30_full" "mimo16_1080p_45s.mkv" 56
Invoke-Probe "dense45_1080_h30_pause" "mimo16_1080p_45s.mkv" 16 -Extra @("--pause-at","7","--pause-for","2.5")
Invoke-Probe "dense45_1080_h30_seek" "mimo16_1080p_45s.mkv" 15 -Extra @("--seek-at","5","--seek-to","25")
Invoke-Probe "dense45_1080_h30_seek30" "mimo16_1080p_45s.mkv" 11 -Extra @("--seek-at","4","--seek-to","30")
# Content-equivalence capture uses untimed PCM output (not a timing test).
Invoke-Probe "full12_h30_identity" "mimo16_12s.mkv" 25 -Taps "identity" -Capture (Join-Path $OutDir "identity12.wav")
Invoke-Probe "dense12_h30_capture" "mimo16_12s.mkv" 25 -Taps "dense" -Capture (Join-Path $OutDir "dense12.wav")
# Optional: real merged ao_aes67 pull AO (custom mpv needs aes67_tx_ffi.dll next to mpv.exe).
if (Test-Path (Join-Path (Split-Path $Mpv) "aes67_tx_ffi.dll")) {
    $aoExtras = @("--audio-channels","7.1","--worker-channels","8","--ao","aes67","--extra-mpv-args",
        "--ao-aes67-interface=$Aes67Interface;--ao-aes67-destination=239.69.67.1;--ao-aes67-port=5068;--ao-aes67-lock-timeout-ms=9000")
    Invoke-Probe "aes67_7p1_dense12" "mimo16_12s.mkv" 24 -Extra $aoExtras
}
