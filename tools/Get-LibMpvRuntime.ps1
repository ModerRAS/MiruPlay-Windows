param(
    [string]$Destination = (Join-Path $PSScriptRoot '..\runtime\libmpv'),
    [string]$ArchivePath = (Join-Path $PSScriptRoot '..\native\runtime-dist\miruplay-libmpv-aes67-0.42.0-miruplay.4.zip')
)

$ErrorActionPreference = 'Stop'
$expectedArchiveHash = '2fb43cd94a1c3392ccf3429c6a1dfb6f26a6fe134c86011a99d8e8a2ab408a51'
$expectedLibraryHash = '30e337059f07123511f446b6ced9ddaa18c8710c27828a22c7bf52d57f285f0a'
$expectedBridgeHash = 'cb72b0756f7a813ebfce99b98844e035c9994c8e891da2357334afd3d79ca6b6'
$expectedDllCount = 140
$archive = [System.IO.Path]::GetFullPath($ArchivePath)
$destination = [System.IO.Path]::GetFullPath($Destination)
$extractDirectory = Join-Path $destination '.extract-libmpv'
$libraryPath = Join-Path $destination 'libmpv-2.dll'
$bridgePath = Join-Path $destination 'aes67_tx_ffi.dll'

if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) {
    throw "AES67 libmpv archive is missing: $archive"
}
$actualArchiveHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
if ($actualArchiveHash -ne $expectedArchiveHash) {
    throw "AES67 libmpv archive digest mismatch: $actualArchiveHash"
}

New-Item -ItemType Directory -Force -Path $destination | Out-Null
Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $extractDirectory | Out-Null
& 7z e $archive '*.dll' "-o$extractDirectory" -y | Out-Null
if ($LASTEXITCODE -ne 0) {
    Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
    throw "7-Zip extraction failed with exit code $LASTEXITCODE."
}
$extractedDlls = @(Get-ChildItem -LiteralPath $extractDirectory -Filter '*.dll' -File)
if ($extractedDlls.Count -ne $expectedDllCount) {
    Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
    throw "AES67 libmpv archive contained $($extractedDlls.Count) DLLs; expected $expectedDllCount."
}
$extractedLibrary = Join-Path $extractDirectory 'libmpv-2.dll'
$extractedBridge = Join-Path $extractDirectory 'aes67_tx_ffi.dll'
if (-not (Test-Path $extractedLibrary) -or -not (Test-Path $extractedBridge)) {
    Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
    throw 'The verified archive must contain libmpv-2.dll and aes67_tx_ffi.dll.'
}
$actualLibraryHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $extractedLibrary).Hash.ToLowerInvariant()
$actualBridgeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $extractedBridge).Hash.ToLowerInvariant()
if ($actualLibraryHash -ne $expectedLibraryHash -or $actualBridgeHash -ne $expectedBridgeHash) {
    Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
    throw "AES67 libmpv runtime digest mismatch: libmpv=$actualLibraryHash bridge=$actualBridgeHash"
}
foreach ($dll in $extractedDlls) {
    Move-Item -LiteralPath $dll.FullName -Destination (Join-Path $destination $dll.Name) -Force
}
Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
Write-Output "archiveSha256=$actualArchiveHash"
Write-Output "libmpvSha256=$actualLibraryHash"
Write-Output "aes67BridgeSha256=$actualBridgeHash"
Write-Output "runtimeDllCount=$expectedDllCount"
