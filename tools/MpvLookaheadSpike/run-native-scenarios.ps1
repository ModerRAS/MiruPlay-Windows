param(
    [Parameter(Mandatory = $true)][string]$Mpv,
    [Parameter(Mandatory = $true)][string]$Fixtures,
    [string]$OutDir = "tools\MpvLookaheadSpike\results-custom"
)
$ErrorActionPreference = "Stop"
$probe = Join-Path (Get-Location) "tools\MpvLookaheadSpike\bin\Release\net10.0\MpvLookaheadSpike.exe"
if (-not (Test-Path $probe)) { throw "Build MpvLookaheadSpike Release first" }
$OutDir = Join-Path (Get-Location) $OutDir
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$env:MPV_LOOKAHEAD_NATIVE = "1"

function Invoke-NativeProbe([string]$Name, [string]$File, [string[]]$ProbeArgs) {
    & $probe probe --mpv $Mpv --file (Join-Path $Fixtures $File) --out (Join-Path $OutDir $Name) --buffer 200 @ProbeArgs
    if ($LASTEXITCODE -ne 0) { throw "probe $Name failed: $LASTEXITCODE" }
}

# 1. H=30 s steady horizon; real 65-tap zero-phase FIR; 20 ms simulated work per 250 ms chunk.
$env:MPV_LOOKAHEAD_H="30"; $env:MPV_LOOKAHEAD_TAPS="65"; $env:MPV_LOOKAHEAD_CHUNK_MS="250"; $env:MPV_LOOKAHEAD_DELAY_MS="20"; $env:MPV_LOOKAHEAD_TAIL="0"
Invoke-NativeProbe "native_h30" "mimo16_45s.mkv" @("--duration","14")
Invoke-NativeProbe "native_pause" "mimo16_45s.mkv" @("--duration","13","--pause-at","2.5","--pause-for","3")
Invoke-NativeProbe "native_eof" "mimo16_12s.mkv" @("--duration","14")
Invoke-NativeProbe "native_pause_eof" "mimo16_12s.mkv" @("--duration","17","--pause-at","10.2","--pause-for","2")
Invoke-NativeProbe "native_seek" "mimo16_45s.mkv" @("--duration","11","--seek-at","3","--seek-to","25")

# 2. Slow worker: forces an in-flight old-generation GPU result during seek/flush.
$env:MPV_LOOKAHEAD_H="4"; $env:MPV_LOOKAHEAD_DELAY_MS="150"
Invoke-NativeProbe "native_gen" "mimo16_45s.mkv" @("--duration","6","--seek-at","1.2","--seek-to","25")

# 3. Non-keyframe seek target: exposes wasted pre-roll compute before the target.
Invoke-NativeProbe "native_stale" "mimo16_45s.mkv" @("--duration","8","--seek-at","1.2","--seek-to","30")

# 4. Fast local worker for byte-level PCM capture.
$env:MPV_LOOKAHEAD_H="1"; $env:MPV_LOOKAHEAD_CHUNK_MS="100"; $env:MPV_LOOKAHEAD_DELAY_MS="0"
$wav = Join-Path $OutDir "native_capture.wav"
$log = Join-Path $OutDir "native_capture.mpv.log"
$err = Join-Path $OutDir "native_capture.stderr.log"
$oldErr = $ErrorActionPreference; $ErrorActionPreference = "Continue"
& $Mpv --no-config --vo=null --ao=pcm --ao-pcm-file=$wav --audio-format=float --audio-channels=16 --msg-level=all=info --log-file=$log (Join-Path $Fixtures "mimo16_12s.mkv") 2> $err | Out-Null
$ErrorActionPreference = $oldErr
if ($LASTEXITCODE -ne 0) { throw "PCM capture failed: $LASTEXITCODE" }
Write-Host "Native spike scenarios written to $OutDir"
