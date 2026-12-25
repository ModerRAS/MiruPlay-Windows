param(
    [string]$Dxc = $env:AES67_DXC
)

$ErrorActionPreference = "Stop"
if (-not $Dxc) {
    $candidates = @(
        (Join-Path $PSScriptRoot ".tools\dxc\dxc.exe"),
        (Join-Path $env:TEMP "dxc-spirv\bin\x64\dxc.exe")
    )
    $cmd = Get-Command dxc.exe -ErrorAction SilentlyContinue
    if ($cmd) { $candidates = @($cmd.Source) + $candidates }
    $Dxc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $Dxc -or -not (Test-Path $Dxc)) {
    throw "DXC not found. Set AES67_DXC or pass -Dxc to a DXC built with SPIR-V codegen (for example the official dxc_YYYY_MM_DD.zip x64 release). The Windows SDK DXC on this machine has no SPIR-V codegen."
}
Write-Host "Using DXC: $Dxc"
$srcDir = Join-Path $PSScriptRoot "Shaders"
$outDir = Join-Path $srcDir "spv"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$common = @("-spirv", "-T", "cs_6_0", "-E", "main", "-O3", "-fspv-target-env=vulkan1.1")
foreach ($name in @("fft", "pack_input", "pack_taps", "store_x", "store_h", "unpack_y", "extract_y")) {
    $src = Join-Path $srcDir "$name.hlsl"
    $dst = Join-Path $outDir "$name.spv"
    & $Dxc @common $src -Fo $dst
    if ($LASTEXITCODE -ne 0) { throw "Shader compilation failed: $name" }
}
foreach ($q in @(1, 2, 4, 8)) {
    & $Dxc @common "-DQVAL=$q" (Join-Path $srcDir "mimo.hlsl") -Fo (Join-Path $outDir "mimo_q$q.spv")
    if ($LASTEXITCODE -ne 0) { throw "Shader compilation failed: mimo_q$q" }
}
Get-ChildItem $outDir -Filter *.spv | Sort-Object Name | Format-Table Name, Length -AutoSize
