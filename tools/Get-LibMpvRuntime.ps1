param(
    [string]$Destination = (Join-Path $PSScriptRoot '..\runtime\libmpv'),
    [string]$ArchivePath = (Join-Path $PSScriptRoot '..\native\runtime-dist\miruplay-libmpv-aes67-0.42.0-miruplay.5.zip')
)

$ErrorActionPreference = 'Stop'
$expectedArchiveHash = 'eb5ac476797dd1a8890d9d026ee4682e17d1da3d11857513d05ecdb40d5f5d55'
$expectedLibraryHash = '6781f21ff688f3119fe00ac2e4b16b05d57f79aaf7e35a08b856b64bede42e2f'
$expectedBridgeHash = 'fa2a710baf50f9381d2fcdadf8c19831fa7b0bd4036d6621ad9605d0ab333c0e'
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
