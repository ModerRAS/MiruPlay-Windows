param(
    [Parameter(Mandatory = $true)][string]$MpvSource,
    [Parameter(Mandatory = $true)][string]$BuildDir,
    [string]$Msys2Root = "C:\Users\ModerRAS\scoop\apps\msys2\current"
)
$ErrorActionPreference = "Stop"
$ucrt = Join-Path $Msys2Root "ucrt64\bin"
$usr = Join-Path $Msys2Root "usr\bin"
$env:PATH = "$ucrt;$usr;$env:PATH"
$env:PKG_CONFIG_PATH = Join-Path $Msys2Root "ucrt64\lib\pkgconfig"

python (Join-Path $PSScriptRoot "apply_mpv_spike.py") $MpvSource
if ($LASTEXITCODE -ne 0) { throw "apply_mpv_spike.py failed" }

$meson = Join-Path $ucrt "meson.exe"
$ninja = Join-Path $ucrt "ninja.exe"
if (-not (Test-Path (Join-Path $BuildDir "build.ninja"))) {
    & $meson setup $BuildDir $MpvSource --buildtype=release -Dlibmpv=false -Dlua=disabled -Djavascript=disabled -Dcplugins=disabled -Dmanpage-build=disabled -Dhtml-build=disabled -Dpdf-build=disabled
    if ($LASTEXITCODE -ne 0) { throw "meson setup failed" }
}
& $ninja -C $BuildDir -j 12
if ($LASTEXITCODE -ne 0) { throw "ninja failed" }
Write-Host "Built: $(Join-Path $BuildDir 'mpv.exe')"
Write-Host "Prefix PATH with: $ucrt;$usr"
