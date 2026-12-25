param(
    [Parameter(Mandatory = $true)][string]$MpvSource,
    [Parameter(Mandatory = $true)][string]$BuildDir,
    [string]$Msys2Root = "C:\Users\ModerRAS\scoop\apps\msys2\current",
    [string]$Aes67Worktree = ""
)
$ErrorActionPreference = "Stop"
# Build a minimal mpv CLI carrying the experimental real-Vulkan lookahead node.
# The GPU worker remains a separate .NET process (this spike embeds no Vulkan in mpv).
$ucrt = Join-Path $Msys2Root "ucrt64\bin"
$usr = Join-Path $Msys2Root "usr\bin"
$env:PATH = "$ucrt;$usr;$env:PATH"
$env:PKG_CONFIG_PATH = Join-Path $Msys2Root "ucrt64\lib\pkgconfig"
python (Join-Path $PSScriptRoot "apply_vk_spike.py") $MpvSource
if ($LASTEXITCODE -ne 0) { throw "apply_vk_spike.py failed" }
if ($Aes67Worktree) {
    python (Join-Path $PSScriptRoot "apply_ao_aes67.py") $MpvSource $Aes67Worktree
    if ($LASTEXITCODE -ne 0) { throw "apply_ao_aes67.py failed" }
}
$meson = Join-Path $ucrt "meson.exe"
$ninja = Join-Path $ucrt "ninja.exe"
if (-not (Test-Path (Join-Path $BuildDir "build.ninja"))) {
    & $meson setup $BuildDir $MpvSource --buildtype=release -Dlibmpv=false -Dlua=disabled -Djavascript=disabled -Dcplugins=disabled -Dmanpage-build=disabled -Dhtml-build=disabled -Dpdf-build=disabled
    if ($LASTEXITCODE -ne 0) { throw "meson setup failed" }
}
& $ninja -C $BuildDir -j 12
if ($LASTEXITCODE -ne 0) { throw "ninja failed" }
if ($Aes67Worktree) {
    $ffi = Join-Path $Aes67Worktree "native\aes67-tx-ffi\target\release\aes67_tx_ffi.dll"
    if (Test-Path $ffi) { Copy-Item $ffi (Join-Path $BuildDir "aes67_tx_ffi.dll") -Force }
}
Write-Host "Built: $(Join-Path $BuildDir 'mpv.exe')"
Write-Host "Runtime DLL PATH prefix: $ucrt;$usr"
