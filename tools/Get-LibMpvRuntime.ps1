param(
    [string]$Destination = (Join-Path $PSScriptRoot '..\runtime\libmpv'),
    [string]$ArchivePath = (Join-Path $PSScriptRoot '..\native\runtime-dist\miruplay-libmpv-spatial-0.42.0-miruplay.6.zip')
)

$ErrorActionPreference = 'Stop'
$expectedArchiveHash = 'e09d0f24f19d6cbef99c6743332c960d2521a6c5be2863e1550ca65fce6779c8'
$expectedLibraryHash = 'b20b715f7667ed4442f45832a88e405d1a686ccfab378c2cb1a53e62178ceb08'
$expectedBridgeHash = 'f549768e90441ff70491f84e3718974d1846c89038e42b4222b0bb53fa5031ee'
$expectedEngineHash = '0e921b352d49a4b6b9ff245a8e1be05880eec50a172b0eda2da690102e43f306'
$expectedDllCount = 144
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
$extractedEngine = Join-Path $extractDirectory 'orender.dll'
if (-not (Test-Path $extractedLibrary) -or -not (Test-Path $extractedBridge) -or -not (Test-Path $extractedEngine)) {
    Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
    throw 'The verified archive must contain libmpv-2.dll, aes67_tx_ffi.dll and orender.dll.'
}
$actualLibraryHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $extractedLibrary).Hash.ToLowerInvariant()
$actualBridgeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $extractedBridge).Hash.ToLowerInvariant()
$actualEngineHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $extractedEngine).Hash.ToLowerInvariant()
if ($actualLibraryHash -ne $expectedLibraryHash -or $actualBridgeHash -ne $expectedBridgeHash -or $actualEngineHash -ne $expectedEngineHash) {
    Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
    throw "AES67 libmpv runtime digest mismatch: libmpv=$actualLibraryHash bridge=$actualBridgeHash engine=$actualEngineHash"
}
foreach ($required in @('harletty_dolby_bridge.dll', 'harletty_dts_bridge.dll', 'harletty_iamf_bridge.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $extractDirectory $required))) {
        Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
        throw "The verified archive must contain $required."
    }
}
foreach ($dll in $extractedDlls) {
    Move-Item -LiteralPath $dll.FullName -Destination (Join-Path $destination $dll.Name) -Force
}
Remove-Item $extractDirectory -Recurse -Force -ErrorAction SilentlyContinue
Write-Output "archiveSha256=$actualArchiveHash"
Write-Output "libmpvSha256=$actualLibraryHash"
Write-Output "aes67BridgeSha256=$actualBridgeHash"
Write-Output "runtimeDllCount=$expectedDllCount"
