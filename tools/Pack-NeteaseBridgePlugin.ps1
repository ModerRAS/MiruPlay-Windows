[CmdletBinding()]
param(
    [string]$OutputPath,
    [string]$SourceDirectory,
    [switch]$PassThru,
    [switch]$Verify
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

if ([string]::IsNullOrWhiteSpace($SourceDirectory)) {
    $SourceDirectory = Join-Path $PSScriptRoot '..\integrations\netease-betterncm-miruplay'
}
$source = [System.IO.Path]::GetFullPath($SourceDirectory)
$manifestPath = Join-Path $source 'manifest.json'
$mainPath = Join-Path $source 'main.js'
$entries = @('manifest.json', 'main.js')

if (-not (Test-Path -LiteralPath $manifestPath) -or -not (Test-Path -LiteralPath $mainPath)) {
    throw "Bridge plugin source is incomplete: $source"
}
$manifest = Get-Content -Raw -Encoding UTF8 -LiteralPath $manifestPath | ConvertFrom-Json
if ($manifest.slug -ne 'miruplay-bridge' -or $manifest.version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Bridge plugin manifest has an unexpected slug or version: $($manifest.slug) $($manifest.version)"
}

function New-BridgePluginArchive {
    param([string]$Destination)
    $directory = Split-Path -Parent $Destination
    if ($directory) { New-Item -ItemType Directory -Force -Path $directory | Out-Null }
    $temp = "$Destination.tmp-$([guid]::NewGuid().ToString('N'))"
    try {
        $stream = [System.IO.File]::Open($temp, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::ReadWrite)
        try {
            $archive = New-Object System.IO.Compression.ZipArchive($stream, [System.IO.Compression.ZipArchiveMode]::Create, $true)
            try {
                foreach ($name in $entries) {
                    $bytes = [System.IO.File]::ReadAllBytes((Join-Path $source $name))
                    $entry = $archive.CreateEntry($name, [System.IO.Compression.CompressionLevel]::Optimal)
                    # Fixed timestamp and entry order keep the archive byte-stable for a given runtime.
                    $entry.LastWriteTime = [System.DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
                    $entryStream = $entry.Open()
                    try { $entryStream.Write($bytes, 0, $bytes.Length) } finally { $entryStream.Dispose() }
                }
            } finally { $archive.Dispose() }
        } finally { $stream.Dispose() }
        [System.IO.File]::Copy($temp, $Destination, $true)
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue }
    }
}

function Assert-BridgePluginArchive {
    param([string]$ArchivePath)
    $archive = [System.IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $names = @($archive.Entries | ForEach-Object FullName | Sort-Object)
        if (($names -join ',') -ne 'main.js,manifest.json') {
            throw "Bridge plugin archive must contain exactly manifest.json and main.js; found: $($names -join ', ')"
        }
        foreach ($name in $entries) {
            $entry = $archive.GetEntry($name)
            $stream = $entry.Open()
            $memory = New-Object System.IO.MemoryStream
            try { $stream.CopyTo($memory) } finally { $stream.Dispose() }
            $packed = $memory.ToArray()
            $expected = [System.IO.File]::ReadAllBytes((Join-Path $source $name))
            if ($packed.Length -ne $expected.Length) { throw "Bridge plugin archive entry $name has a different length." }
            for ($i = 0; $i -lt $expected.Length; $i++) {
                if ($packed[$i] -ne $expected[$i]) { throw "Bridge plugin archive entry $name does not match the source file." }
            }
        }
    } finally { $archive.Dispose() }
}

function Get-BridgePluginDigest { param([string]$ArchivePath) (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant() }

if ($Verify) {
    $verifyRoot = Join-Path ([System.IO.Path]::GetTempPath()) "miruplay-bridge-pack-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Force -Path $verifyRoot | Out-Null
    try {
        $first = Join-Path $verifyRoot 'first\MiruPlayBridge.plugin'
        $second = Join-Path $verifyRoot 'second\MiruPlayBridge.plugin'
        New-BridgePluginArchive $first
        New-BridgePluginArchive $second
        Assert-BridgePluginArchive $first
        $firstDigest = Get-BridgePluginDigest $first
        if ($firstDigest -ne (Get-BridgePluginDigest $second)) { throw 'Bridge plugin archive is not reproducible across two pack runs.' }
        Write-Output "Bridge plugin package verified: $($manifest.name) $($manifest.version) sha256=$firstDigest bytes=$((Get-Item -LiteralPath $first).Length)"
    } finally {
        Remove-Item -LiteralPath $verifyRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if (-not [string]::IsNullOrWhiteSpace($OutputPath)) {
    $destination = [System.IO.Path]::GetFullPath($OutputPath)
    New-BridgePluginArchive $destination
    Assert-BridgePluginArchive $destination
    $digest = Get-BridgePluginDigest $destination
    if ($PassThru) {
        [pscustomobject]@{
            Name = [string]$manifest.name
            Slug = [string]$manifest.slug
            Version = [string]$manifest.version
            Path = $destination
            Sha256 = $digest
            Length = (Get-Item -LiteralPath $destination).Length
        }
    }
}
elseif (-not $Verify) {
    throw 'Specify -OutputPath, -Verify, or both.'
}
