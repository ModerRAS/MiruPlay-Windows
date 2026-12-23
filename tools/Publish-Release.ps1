[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version = '0.2.0',
    [ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')]
    [string]$GitHubRepository = 'ModerRAS/MiruPlay-Windows',
    [ValidateSet('win-x64')]
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$ArtifactsDirectory,
    [string]$CertificatePath,
    [string]$CertificatePassword,
    [string]$TimestampUrl = 'http://timestamp.digicert.com',
    [switch]$SkipInstaller,
    [switch]$SkipLibMpvDownload,
    [switch]$SkipSdl3Download,
    [switch]$SkipAnime4KDownload
)

$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ([string]::IsNullOrWhiteSpace($ArtifactsDirectory)) { $ArtifactsDirectory = Join-Path $root 'artifacts' }
$artifacts = [System.IO.Path]::GetFullPath($ArtifactsDirectory)
$releaseDirectory = Join-Path $artifacts 'release'
 $publishDirectory = Join-Path $artifacts "publish\$RuntimeIdentifier\MiruPlay"
 $symbolsDirectory = Join-Path $artifacts "symbols\$RuntimeIdentifier"
$libMpvDirectory = Join-Path $root 'runtime\libmpv'
$libMpvPath = Join-Path $libMpvDirectory 'libmpv-2.dll'
$sdl3Directory = Join-Path $root 'runtime\sdl3'
$sdl3Path = Join-Path $sdl3Directory 'SDL3.dll'
$anime4kDirectory = Join-Path $root 'runtime\shaders\anime4k'
$anime4kArchiveHash = '139cd282086457c5adc79caf7b75b8b825091d71c9b54958c18745fea62d7ed7'
$anime4kFiles = @(
    'Anime4K_Clamp_Highlights.glsl',
    'Anime4K_Restore_CNN_M.glsl',
    'Anime4K_Restore_CNN_S.glsl',
    'Anime4K_Restore_CNN_Soft_M.glsl',
    'Anime4K_Upscale_CNN_x2_M.glsl',
    'Anime4K_Upscale_CNN_x2_S.glsl',
    'Anime4K_Upscale_Denoise_CNN_x2_M.glsl',
    'Anime4K_AutoDownscalePre_x2.glsl',
    'Anime4K_AutoDownscalePre_x4.glsl'
)
$project = Join-Path $root 'src\MiruPlay.Windows\MiruPlay.Windows.csproj'
$installerScript = Join-Path $root 'installer\MiruPlay.iss'

function Invoke-Checked {
    param([scriptblock]$Command, [string]$FailureMessage)
    & $Command
    if ($null -ne $LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "$FailureMessage (exit code $LASTEXITCODE)" }
}

function Copy-ThirdPartyLicenses {
    param([string]$ProjectAssetsPath, [string]$Destination)

    $assets = Get-Content $ProjectAssetsPath -Raw | ConvertFrom-Json
    $packageRoot = $assets.packageFolders.PSObject.Properties.Name | Select-Object -First 1
    $targetName = $assets.targets.PSObject.Properties.Name |
        Where-Object { $_ -like "*/$RuntimeIdentifier" } |
        Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($targetName)) {
        throw "NuGet assets do not contain a $RuntimeIdentifier target."
    }

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Copy-Item (Join-Path $root 'licenses\*') $Destination -Recurse -Force

    $packageIndex = @()
    $target = $assets.targets.PSObject.Properties[$targetName].Value
    foreach ($property in $target.PSObject.Properties) {
        if ($property.Value.type -ne 'package') { continue }

        $separator = $property.Name.LastIndexOf('/')
        $packageId = $property.Name.Substring(0, $separator)
        $packageVersion = $property.Name.Substring($separator + 1)
        $packageDirectory = Join-Path $packageRoot (Join-Path $packageId.ToLowerInvariant() $packageVersion)
        $nuspec = Get-ChildItem $packageDirectory -Filter '*.nuspec' | Select-Object -First 1
        $nuspecText = Get-Content $nuspec.FullName -Raw
        $license = if ($nuspecText -match '<license[^>]*>([^<]+)</license>') { $Matches[1] } else { 'See packaged metadata' }
        $repository = if ($nuspecText -match '<repository[^>]*url="([^"]+)"') { $Matches[1] } else { $null }
        foreach ($licenseFile in @(Get-ChildItem $packageDirectory -File | Where-Object {
            $_.Name -match '^(LICENSE|NOTICE|THIRD-PARTY-NOTICES)'
        })) {
            Copy-Item $licenseFile.FullName (Join-Path $Destination "$packageId-$packageVersion-$($licenseFile.Name)") -Force
        }
        $packageIndex += [ordered]@{
            id = $packageId
            version = $packageVersion
            license = $license
            repository = $repository
        }
    }

    $framework = $assets.project.frameworks.PSObject.Properties.Value | Select-Object -First 1
    foreach ($dependency in @($framework.downloadDependencies)) {
        $runtimeVersion = ([string]$dependency.version).Trim('[', ']').Split(',')[0]
        $runtimeDirectory = Join-Path $packageRoot (Join-Path $dependency.name.ToLowerInvariant() $runtimeVersion)
        foreach ($licenseFile in @(Get-ChildItem $runtimeDirectory -File | Where-Object {
            $_.Name -match '^(LICENSE|NOTICE|THIRD-PARTY-NOTICES)'
        })) {
            Copy-Item $licenseFile.FullName (Join-Path $Destination "$($dependency.name)-$runtimeVersion-$($licenseFile.Name)") -Force
        }
        $packageIndex += [ordered]@{
            id = $dependency.name
            version = $runtimeVersion
            license = 'See packaged runtime license and third-party notices'
            repository = 'https://github.com/dotnet/dotnet'
        }
    }

    [System.IO.File]::WriteAllText(
        (Join-Path $Destination 'NuGet-Packages.json'),
        ($packageIndex | ConvertTo-Json -Depth 4),
        [System.Text.UTF8Encoding]::new($false))
}

function Find-SignTool {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $tool = Get-ChildItem -Path $kits -Filter signtool.exe -File -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if (-not $tool) { throw 'signtool.exe was not found in the Windows SDK.' }
    return $tool.FullName
}

function Sign-File {
    param([string]$Path, [string]$SignTool)
    $arguments = @('sign', '/fd', 'SHA256')
    if (-not [string]::IsNullOrWhiteSpace($TimestampUrl)) {
        $arguments += @('/td', 'SHA256', '/tr', $TimestampUrl)
    }
    $arguments += @('/f', $CertificatePath)
    if (-not [string]::IsNullOrEmpty($CertificatePassword)) {
        $arguments += @('/p', $CertificatePassword)
    }
    $arguments += $Path
    & $SignTool @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Authenticode signing failed for $Path" }
    & $SignTool verify /pa /v $Path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Authenticode verification failed for $Path" }
}

function Find-Iscc {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )
    $match = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $match) { throw 'Inno Setup 6 is required. Install JRSoftware.InnoSetup or use -SkipInstaller.' }
    return $match
}

if (-not (Test-Path $libMpvPath)) {
    if ($SkipLibMpvDownload) { throw "libmpv runtime is missing: $libMpvPath" }
    Invoke-Checked { & (Join-Path $PSScriptRoot 'Get-LibMpvRuntime.ps1') -Destination $libMpvDirectory } 'AES67 libmpv runtime acquisition failed'
}
$expectedLibMpvHash = '7909d13f2523a6075b4b0717647dbb3308f9b34ace22b5b53735f9a7945c5b05'
$expectedAes67BridgeHash = 'f549768e90441ff70491f84e3718974d1846c89038e42b4222b0bb53fa5031ee'
$expectedLibMpvDllCount = 144
$actualLibMpvHash = (Get-FileHash -Algorithm SHA256 $libMpvPath).Hash.ToLowerInvariant()
if ($actualLibMpvHash -ne $expectedLibMpvHash) {
    throw "AES67 libmpv runtime digest mismatch: $actualLibMpvHash"
}
$bridgePath = Join-Path $libMpvDirectory 'aes67_tx_ffi.dll'
if (-not (Test-Path -LiteralPath $bridgePath)) { throw "AES67 bridge is missing: $bridgePath" }
$actualAes67BridgeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $bridgePath).Hash.ToLowerInvariant()
if ($actualAes67BridgeHash -ne $expectedAes67BridgeHash) {
    throw "AES67 bridge digest mismatch: $actualAes67BridgeHash"
}
$actualLibMpvDllCount = @(Get-ChildItem -LiteralPath $libMpvDirectory -Filter '*.dll' -File).Count
if ($actualLibMpvDllCount -ne $expectedLibMpvDllCount) {
    throw "AES67 runtime DLL count mismatch: $actualLibMpvDllCount (expected $expectedLibMpvDllCount)"
}

if (-not (Test-Path $sdl3Path)) {
    if ($SkipSdl3Download) { throw "SDL3 runtime is missing: $sdl3Path" }
    Invoke-Checked { & (Join-Path $PSScriptRoot 'Get-Sdl3Runtime.ps1') -Destination $sdl3Directory } 'SDL3 runtime download failed'
}
$expectedSdl3Hash = '66844f10251cc1c10619ed5d8e4e3224f564900ee6d69ba87d63de782addae40'
$actualSdl3Hash = (Get-FileHash -Algorithm SHA256 $sdl3Path).Hash.ToLowerInvariant()
if ($actualSdl3Hash -ne $expectedSdl3Hash) {
    throw "SDL3 runtime digest mismatch: $actualSdl3Hash"
}

$missingAnime4K = @($anime4kFiles | Where-Object { -not (Test-Path (Join-Path $anime4kDirectory $_)) })
if ($missingAnime4K.Count -gt 0) {
    if ($SkipAnime4KDownload) { throw "Anime4K shader assets are missing: $($missingAnime4K -join ', ')" }
    Invoke-Checked { & (Join-Path $PSScriptRoot 'Get-Anime4KShaders.ps1') -Destination $anime4kDirectory } 'Anime4K shader download failed'
}
foreach ($file in $anime4kFiles) {
    if (-not (Test-Path (Join-Path $anime4kDirectory $file))) {
        throw "Anime4K shader is missing after download: $file"
    }
}

Remove-Item $publishDirectory, $symbolsDirectory, $releaseDirectory -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $publishDirectory, $symbolsDirectory, $releaseDirectory | Out-Null

Invoke-Checked {
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -p:Version=$Version -p:PublishTrimmed=false -o $publishDirectory
} 'dotnet publish failed'

$publishedRuntimeDirectory = Join-Path $publishDirectory 'runtime\libmpv'
$publishedLibMpvPath = Join-Path $publishedRuntimeDirectory 'libmpv-2.dll'
if (-not (Test-Path -LiteralPath $publishedLibMpvPath)) { throw "libmpv runtime was not copied into the publish output: $publishedLibMpvPath" }
$publishedLibMpvHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $publishedLibMpvPath).Hash.ToLowerInvariant()
if ($publishedLibMpvHash -ne $actualLibMpvHash) { throw "Published AES67 libmpv runtime digest mismatch: $publishedLibMpvHash" }
if (-not (Test-Path -LiteralPath (Join-Path $publishedRuntimeDirectory 'aes67_tx_ffi.dll'))) { throw 'Published output is missing aes67_tx_ffi.dll.' }
$publishedRuntimeDllCount = @(Get-ChildItem -LiteralPath $publishedRuntimeDirectory -Filter '*.dll' -File).Count
if ($publishedRuntimeDllCount -ne $expectedLibMpvDllCount) { throw "Published AES67 runtime has $publishedRuntimeDllCount DLLs; expected $expectedLibMpvDllCount." }

$publishedSdl3Path = Join-Path $publishDirectory 'runtime\sdl3\SDL3.dll'
if (-not (Test-Path $publishedSdl3Path)) {
    throw "SDL3 runtime was not copied into the publish output: $publishedSdl3Path"
}
$publishedSdl3Hash = (Get-FileHash -Algorithm SHA256 $publishedSdl3Path).Hash.ToLowerInvariant()
if ($publishedSdl3Hash -ne $actualSdl3Hash) {
    throw "Published SDL3 runtime digest mismatch: $publishedSdl3Hash"
}

foreach ($file in @('LICENSE', 'README.md', 'THIRD-PARTY-NOTICES.md')) {
    Copy-Item (Join-Path $root $file) $publishDirectory
}
if (Test-Path (Join-Path $publishDirectory 'runtime\enhance')) {
    throw 'Publish output must not bundle runtime/enhance; the RIFE pack is a separate importable archive.'
}
Copy-ThirdPartyLicenses (Join-Path $root 'src\MiruPlay.Windows\obj\project.assets.json') (Join-Path $publishDirectory 'licenses')
$signed = -not [string]::IsNullOrWhiteSpace($CertificatePath)
$signTool = $null
if ($signed) {
    if (-not (Test-Path $CertificatePath)) { throw "Signing certificate was not found: $CertificatePath" }
    $signTool = Find-SignTool
    Sign-File (Join-Path $publishDirectory 'MiruPlay.exe') $signTool
    Sign-File (Join-Path $publishDirectory 'MiruPlay.dll') $signTool
}

# NetEase bridge plugin: packed from source on every release, shipped inside the app payload.
$bridgeSourceDirectory = Join-Path $root 'integrations\netease-betterncm-miruplay'
$bridgePayloadRelativePath = 'integrations/netease-bridge/MiruPlayBridge.plugin'
$bridgePayloadPath = Join-Path $publishDirectory 'integrations\netease-bridge\MiruPlayBridge.plugin'
$bridgePacked = & (Join-Path $PSScriptRoot 'Pack-NeteaseBridgePlugin.ps1') -SourceDirectory $bridgeSourceDirectory -OutputPath $bridgePayloadPath -PassThru
if ($null -eq $bridgePacked -or [string]::IsNullOrWhiteSpace($bridgePacked.Version)) {
    throw 'NetEase bridge plugin packing did not return package metadata.'
}
$bridgePluginVersion = [string]$bridgePacked.Version
$bridgePluginSha256 = [string]$bridgePacked.Sha256
$bridgeManualAssetName = "MiruPlayBridge-$bridgePluginVersion.plugin"
Copy-Item -LiteralPath $bridgePayloadPath -Destination (Join-Path $releaseDirectory $bridgeManualAssetName)
$betterNcmVersion = '1.3.4'
$betterNcmLoaderSha256 = 'a7c77af418d7940e63faa58ea036fba1f4baad497947109ea52ed78c8e86608f'
$betterNcmDownloadUrl = "https://github.com/std-microblock/chromatic/releases/download/$betterNcmVersion/BetterNCMII.dll"
Write-Output "NetEase bridge plugin: $bridgePayloadPath (v$bridgePluginVersion, sha256 $bridgePluginSha256)"

$sourceRevision = if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_SHA)) {
    $env:GITHUB_SHA
} elseif (-not (Test-Path (Join-Path $root '.git'))) {
    'source-export'
} else {
    $gitStatus = @(& git -C $root status --porcelain)
    if ($LASTEXITCODE -ne 0) {
        throw 'Git source revision inspection failed.'
    } elseif ($gitStatus.Count -gt 0) {
        'working-tree'
    } else {
        $revision = & git -C $root rev-parse HEAD
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($revision)) {
            $revision.Trim()
        } else {
            'source-export'
        }
    }
}
$global:LASTEXITCODE = 0
$manifest = [ordered]@{
    schemaVersion = 1
    appVersion = $Version
    runtimeIdentifier = $RuntimeIdentifier
    deployment = 'self-contained'
    targetFramework = 'net10.0-windows'
    dotnetSdk = (dotnet --version).Trim()
    generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
    sourceRevision = $sourceRevision
    signing = if ($signed) { 'authenticode' } else { 'unsigned' }
    libmpv = [ordered]@{
        version = '20261111-git-bcde6b93cc'
        library = 'runtime/libmpv/libmpv-2.dll'
        librarySha256 = $actualLibMpvHash
        distribution = 'shinchiro/mpv-winbuild-cmake'
    }
    sdl3 = [ordered]@{
        version = '3.4.20'
        library = 'runtime/sdl3/SDL3.dll'
        librarySha256 = $actualSdl3Hash
        distribution = 'libsdl-org/SDL'
    }
    shaders = [ordered]@{
        anime4k = [ordered]@{
            version = '4.0.1'
            asset = 'Anime4K_v4.0.zip'
            archiveSha256 = $anime4kArchiveHash
            directory = 'runtime/shaders/anime4k'
            files = @($anime4kFiles | ForEach-Object {
                [ordered]@{
                    name = $_
                    sha256 = (Get-FileHash (Join-Path $anime4kDirectory $_) -Algorithm SHA256).Hash.ToLowerInvariant()
                }
            })
        }
    }
    neteaseBridge = [ordered]@{
        name = [string]$bridgePacked.Name
        version = $bridgePluginVersion
        plugin = $bridgePayloadRelativePath
        sha256 = $bridgePluginSha256
        manualAsset = $bridgeManualAssetName
        betterNcm = [ordered]@{
            version = $betterNcmVersion
            loader = 'msimg32.dll'
            downloadUrl = $betterNcmDownloadUrl
            sha256 = $betterNcmLoaderSha256
        }
    }
}
 $manifestPath = Join-Path $releaseDirectory 'release-manifest.json'
[System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6), [System.Text.UTF8Encoding]::new($false))
Copy-Item $manifestPath (Join-Path $publishDirectory 'release-manifest.json')

$symbolFiles = Get-ChildItem $publishDirectory -Filter *.pdb -File -Recurse
 $symbolsArchive = Join-Path $releaseDirectory "MiruPlay-$Version-$RuntimeIdentifier-symbols.zip"
if ($symbolFiles.Count -gt 0) {
    foreach ($symbol in $symbolFiles) { Copy-Item $symbol.FullName $symbolsDirectory }
    Compress-Archive -Path (Join-Path $symbolsDirectory '*') -DestinationPath $symbolsArchive -CompressionLevel Optimal
    $symbolFiles | Remove-Item -Force
}

 $portableArchive = Join-Path $releaseDirectory "MiruPlay-$Version-$RuntimeIdentifier-portable.zip"
Compress-Archive -Path (Join-Path $publishDirectory '*') -DestinationPath $portableArchive -CompressionLevel Optimal

if (-not $SkipInstaller) {
    $iscc = Find-Iscc
    $versionMatch = [regex]::Match($Version, '^(\d+)\.(\d+)\.(\d+)')
    $numericVersion = "$($versionMatch.Groups[1].Value).$($versionMatch.Groups[2].Value).$($versionMatch.Groups[3].Value).0"
     $setupBaseName = "MiruPlay-$Version-$RuntimeIdentifier-setup"
     & $iscc /Qp "/DSourceDir=$publishDirectory" "/DAppVersion=$Version" "/DVersionNumeric=$numericVersion" "/DOutputDir=$releaseDirectory" "/DOutputBaseFilename=$setupBaseName" $installerScript | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed (exit code $LASTEXITCODE)" }
    $setupPath = Join-Path $releaseDirectory "$setupBaseName.exe"
    if ($signed) { Sign-File $setupPath $signTool }

    $setupAsset = Get-Item $setupPath
    $tagName = "v$Version"
    $releaseRoot = "https://github.com/$GitHubRepository"
    $escapedTag = [Uri]::EscapeDataString($tagName)
    $escapedAsset = [Uri]::EscapeDataString($setupAsset.Name)
    $windowsUpdate = [ordered]@{
        versionName = "$Version.0"
        versionCode = $null
         releaseName = "MiruPlay $Version"
        tagName = $tagName
        publishedAt = [DateTimeOffset]::UtcNow.ToString('O')
        releaseUrl = "$releaseRoot/releases/tag/$escapedTag"
        assetName = $setupAsset.Name
        assetSizeBytes = [long]$setupAsset.Length
        downloadUrl = "$releaseRoot/releases/download/$escapedTag/$escapedAsset"
        sha256 = (Get-FileHash $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    }
     $windowsUpdatePath = Join-Path $releaseDirectory 'windows-update.json'
    [System.IO.File]::WriteAllText($windowsUpdatePath, ($windowsUpdate | ConvertTo-Json -Depth 4), [System.Text.UTF8Encoding]::new($false))
    Write-Output "Windows update manifest: $windowsUpdatePath"
}

$checksumPath = Join-Path $releaseDirectory 'SHA256SUMS.txt'
Get-ChildItem $releaseDirectory -File |
    Where-Object { $_.Name -ne 'SHA256SUMS.txt' } |
    Sort-Object Name |
    ForEach-Object { "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name } |
    Set-Content $checksumPath -Encoding ascii

Write-Output "Release artifacts: $releaseDirectory"
Get-ChildItem $releaseDirectory -File | Sort-Object Name | Select-Object Name, Length
