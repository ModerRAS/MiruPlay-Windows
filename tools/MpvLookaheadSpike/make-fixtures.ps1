param(
    [string]$OutDir = (Join-Path $env:TEMP "miruplay-mpv-lookahead-fixtures"),
    [string]$Ffmpeg = "ffmpeg"
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function New-MimoFixture([int]$Seconds) {
    $out = Join-Path $OutDir ("mimo16_{0}s.mkv" -f $Seconds)
    if (Test-Path $out) { Write-Host "exists: $out"; return }
    $filter = "[0:a]volume=0.25,pan=16c|c0=c0|c1=c0|c2=c0|c3=c0|c4=c0|c5=c0|c6=c0|c7=c0|c8=c0|c9=c0|c10=c0|c11=c0|c12=c0|c13=c0|c14=c0|c15=c0[a]"
    & $Ffmpeg -hide_banner -loglevel error -y `
        -f lavfi -i "sine=frequency=440:sample_rate=48000:duration=$Seconds" `
        -f lavfi -i "testsrc2=size=320x180:rate=30:duration=$Seconds" `
        -filter_complex $filter -map "[a]" -map 1:v `
        -c:a pcm_s16le -c:v libx264 -preset ultrafast -crf 35 -pix_fmt yuv420p -shortest $out
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed for $out" }
    Write-Host "created: $out"
}

New-MimoFixture 12
New-MimoFixture 75
