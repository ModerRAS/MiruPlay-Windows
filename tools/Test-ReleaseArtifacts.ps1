[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$ReleaseDirectory,
    [switch]$SkipInstaller,
    [switch]$SkipLaunch
)

$ErrorActionPreference = 'Stop'
$release = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReleaseDirectory)
$manifestPath = Join-Path $release 'release-manifest.json'
$checksumsPath = Join-Path $release 'SHA256SUMS.txt'
if (-not (Test-Path $manifestPath) -or -not (Test-Path $checksumsPath)) {
    throw 'release-manifest.json and SHA256SUMS.txt are required.'
}
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
if ($null -ne $manifest.edition -or $null -ne $manifest.enhancement) {
    throw 'release-manifest.json must not declare an edition or a bundled enhancement section.'
}
$portable = Get-ChildItem $release -Filter "MiruPlay-$($manifest.appVersion)-$($manifest.runtimeIdentifier)-portable.zip" -File | Select-Object -First 1
$setup = Get-ChildItem $release -Filter "MiruPlay-$($manifest.appVersion)-$($manifest.runtimeIdentifier)-setup.exe" -File | Select-Object -First 1
if (-not $portable) { throw 'Portable release archive was not found.' }
if (-not $SkipInstaller -and -not $setup) { throw 'Installer release artifact was not found.' }
if (-not $SkipInstaller) {
    $updateManifestPath = Join-Path $release 'windows-update.json'
    if (-not (Test-Path $updateManifestPath)) { throw 'windows-update.json is required when the installer is included.' }
    $update = Get-Content $updateManifestPath -Raw | ConvertFrom-Json
    $releaseUri = [Uri]$update.releaseUrl
    $downloadUri = [Uri]$update.downloadUrl
    $setupHash = (Get-FileHash $setup.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($update.versionName -ne "$($manifest.appVersion).0" -or $update.assetName -ne $setup.Name -or
        [long]$update.assetSizeBytes -ne $setup.Length -or $update.sha256 -ne $setupHash -or
        $releaseUri.Scheme -ne 'https' -or $downloadUri.Scheme -ne 'https' -or
        $releaseUri.UserInfo -or $downloadUri.UserInfo -or $releaseUri.Fragment -or $downloadUri.Fragment -or
        -not $downloadUri.AbsolutePath.EndsWith("/$([Uri]::EscapeDataString($setup.Name))", [StringComparison]::OrdinalIgnoreCase)) {
        throw 'windows-update.json does not match the Setup artifact or contains an unsafe URL.'
    }
}

$verifiedHashes = 0
foreach ($line in Get-Content $checksumsPath) {
    if ($line -notmatch '^([0-9a-f]{64})  (.+)$') { throw "Invalid checksum line: $line" }
    $path = Join-Path $release $Matches[2]
    if (-not (Test-Path $path)) { throw "Checksummed artifact is missing: $($Matches[2])" }
    $actual = (Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $Matches[1]) { throw "SHA-256 mismatch for $($Matches[2])" }
    $verifiedHashes++
}

function Test-AppLaunch {
    param([string]$Executable)
    $process = Start-Process -FilePath $Executable -WorkingDirectory (Split-Path $Executable) -PassThru
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        while (-not $process.HasExited -and $process.MainWindowHandle -eq [IntPtr]::Zero -and [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 250
            $process.Refresh()
        }
        if ($process.HasExited) { throw "MiruPlay exited during launch with code $($process.ExitCode)." }
        if ($process.MainWindowHandle -eq [IntPtr]::Zero) { throw 'MiruPlay did not create a main window within 20 seconds.' }
    }
    finally {
        if (-not $process.HasExited) {
            $process.CloseMainWindow() | Out-Null
            if (-not $process.WaitForExit(20000)) {
                $process.Kill()
                throw 'MiruPlay did not exit cleanly after its window was closed.'
            }
        }
        $process.Dispose()
    }
}

$temp = Join-Path ([System.IO.Path]::GetTempPath()) "miruplay-release-$([Guid]::NewGuid().ToString('N'))"
$portableDirectory = Join-Path $temp 'portable'
$installDirectory = Join-Path $temp 'installed'
New-Item -ItemType Directory -Force -Path $portableDirectory | Out-Null
try {
    Expand-Archive $portable.FullName $portableDirectory
    foreach ($required in @(
        'MiruPlay.exe',
        'MiruPlay.dll',
        'LICENSE',
        'README.md',
        'THIRD-PARTY-NOTICES.md',
        'release-manifest.json',
        'runtime\libmpv\libmpv-2.dll',
        'runtime\libmpv\aes67_tx_ffi.dll',
        'runtime\sdl3\SDL3.dll',
        'runtime\shaders\anime4k\Anime4K_Clamp_Highlights.glsl',
        'runtime\shaders\anime4k\Anime4K_Upscale_CNN_x2_M.glsl',
        'licenses\Anime4K-MIT.txt',
        'licenses\NuGet-Packages.json',
        'licenses\Apache-2.0.txt',
        'licenses\mpv-Copyright.txt'
    )) {
        if (-not (Test-Path (Join-Path $portableDirectory $required))) { throw "Portable package is missing $required" }
    }
    $versionPattern = '^' + [regex]::Escape([string]$manifest.appVersion) + '(\+|$)'
    $portableDll = Join-Path $portableDirectory 'MiruPlay.dll'
    $portableProductVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($portableDll).ProductVersion
    if ($portableProductVersion -notmatch $versionPattern) {
        throw "Portable MiruPlay.dll version '$portableProductVersion' does not match release version $($manifest.appVersion)."
    }
    if (Test-Path (Join-Path $portableDirectory 'runtime\enhance')) {
        throw 'Portable package must not contain runtime/enhance; the RIFE pack is a separate importable archive.'
    }
    if (Test-Path (Join-Path $portableDirectory 'edition.txt')) {
        throw 'Portable package must not contain edition.txt.'
    }

    if (-not $manifest.sdl3) { throw 'release-manifest.json is missing the SDL3 runtime metadata section.' }
    if ($manifest.sdl3.version -ne '3.4.20') { throw "Unexpected SDL3 version in manifest: $($manifest.sdl3.version)" }
    if ($manifest.sdl3.library -ne 'runtime/sdl3/SDL3.dll') { throw "Unexpected SDL3 manifest path: $($manifest.sdl3.library)" }
    if ($manifest.sdl3.distribution -ne 'libsdl-org/SDL') { throw "Unexpected SDL3 distribution: $($manifest.sdl3.distribution)" }
    if ($manifest.sdl3.librarySha256.Length -ne 64 -or $manifest.sdl3.librarySha256 -match '[^0-9a-f]') { throw 'SDL3 manifest digest is not a lowercase SHA-256.' }
    $portableSdl3 = Join-Path $portableDirectory 'runtime\sdl3\SDL3.dll'
    $portableSdl3Hash = (Get-FileHash $portableSdl3 -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($portableSdl3Hash -ne $manifest.sdl3.librarySha256) { throw 'Portable SDL3 runtime digest does not match release-manifest.json.' }

    if (-not $manifest.shaders -or -not $manifest.shaders.anime4k) { throw 'release-manifest.json is missing the Anime4K shader metadata section.' }
    $anime4k = $manifest.shaders.anime4k
    if ($anime4k.version -ne '4.0.1') { throw "Unexpected Anime4K version in manifest: $($anime4k.version)" }
    if ($anime4k.archiveSha256 -ne '139cd282086457c5adc79caf7b75b8b825091d71c9b54958c18745fea62d7ed7') { throw 'Anime4K archive digest in manifest is unexpected.' }
    if ($anime4k.directory -ne 'runtime/shaders/anime4k') { throw "Unexpected Anime4K manifest path: $($anime4k.directory)" }
    $anime4kFiles = @($anime4k.files)
    if ($anime4kFiles.Count -ne 9) { throw "Anime4K manifest lists $($anime4kFiles.Count) shader files, expected 9." }
    foreach ($shader in $anime4kFiles) {
        if ($shader.name -notmatch '^Anime4K_[A-Za-z0-9_]+_x?[0-9]?\.glsl$' -and $shader.name -notmatch '^Anime4K_[A-Za-z0-9_]+\.glsl$') { throw "Unexpected Anime4K shader file name: $($shader.name)" }
        if ($shader.sha256.Length -ne 64 -or $shader.sha256 -match '[^0-9a-f]') { throw "Anime4K shader digest is not a lowercase SHA-256: $($shader.name)" }
        $shaderPath = Join-Path $portableDirectory (Join-Path 'runtime\shaders\anime4k' $shader.name)
        if (-not (Test-Path $shaderPath)) { throw "Portable package is missing Anime4K shader $($shader.name)" }
        $shaderHash = (Get-FileHash $shaderPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($shaderHash -ne $shader.sha256) { throw "Anime4K shader digest does not match the manifest: $($shader.name)" }
    }

    if (-not $manifest.neteaseBridge) { throw 'release-manifest.json is missing the NetEase bridge metadata section.' }
    $bridge = $manifest.neteaseBridge
    if ($bridge.version -notmatch '^\d+\.\d+\.\d+$') { throw "Unexpected NetEase bridge plugin version: $($bridge.version)" }
    if ($bridge.plugin -ne 'integrations/netease-bridge/MiruPlayBridge.plugin') { throw "Unexpected NetEase bridge plugin path: $($bridge.plugin)" }
    if ($bridge.sha256.Length -ne 64 -or $bridge.sha256 -match '[^0-9a-f]') { throw 'NetEase bridge plugin digest is not a lowercase SHA-256.' }
    $bridgePath = Join-Path $portableDirectory 'integrations\netease-bridge\MiruPlayBridge.plugin'
    if (-not (Test-Path $bridgePath)) { throw 'Portable package is missing the bundled NetEase bridge plugin payload.' }
    if ((Get-FileHash $bridgePath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $bridge.sha256) {
        throw 'Bundled NetEase bridge plugin digest does not match release-manifest.json.'
    }
    $bridgeManualAssetName = "MiruPlayBridge-$($bridge.version).plugin"
    if ($bridge.manualAsset -ne $bridgeManualAssetName) { throw "Unexpected NetEase bridge manual asset name: $($bridge.manualAsset)" }
    $bridgeManualAsset = Join-Path $release $bridgeManualAssetName
    if (-not (Test-Path $bridgeManualAsset)) { throw "Release is missing the manual plugin asset $bridgeManualAssetName." }
    if ((Get-FileHash $bridgeManualAsset -Algorithm SHA256).Hash.ToLowerInvariant() -ne $bridge.sha256) {
        throw 'Manual NetEase bridge plugin asset digest does not match release-manifest.json.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $bridgeArchive = [System.IO.Compression.ZipFile]::OpenRead($bridgePath)
    try {
        $bridgeEntries = @($bridgeArchive.Entries | ForEach-Object FullName | Sort-Object)
        if (($bridgeEntries -join ',') -ne 'main.js,manifest.json') {
            throw "Bundled NetEase bridge plugin must contain only main.js and manifest.json; found $($bridgeEntries -join ', ')."
        }
        $bridgeManifestEntry = $bridgeArchive.GetEntry('manifest.json')
        $bridgeReader = New-Object System.IO.StreamReader($bridgeManifestEntry.Open(), [System.Text.Encoding]::UTF8)
        try { $bundledBridgeManifest = $bridgeReader.ReadToEnd() | ConvertFrom-Json } finally { $bridgeReader.Dispose() }
        if ($bundledBridgeManifest.slug -ne 'miruplay-bridge' -or $bundledBridgeManifest.version -ne $bridge.version) {
            throw 'Bundled NetEase bridge plugin manifest does not match release-manifest.json.'
        }
    } finally { $bridgeArchive.Dispose() }
    if (-not $bridge.betterNcm -or $bridge.betterNcm.version -notmatch '^\d+\.\d+\.\d+$') {
        throw 'release-manifest.json is missing pinned BetterNCM loader metadata.'
    }
    $loaderUri = [Uri]$bridge.betterNcm.downloadUrl
    if ($loaderUri.Scheme -ne 'https' -or $loaderUri.UserInfo -or $loaderUri.Fragment) {
        throw 'BetterNCM loader URL is not a plain HTTPS release asset URL.'
    }
    if ($bridge.betterNcm.sha256.Length -ne 64 -or $bridge.betterNcm.sha256 -match '[^0-9a-f]') {
        throw 'BetterNCM loader digest is not a lowercase SHA-256.'
    }

    $portableMpvFiles = @(Get-ChildItem $portableDirectory -Filter 'mpv.exe' -File -Recurse)
    if ((Test-Path (Join-Path $portableDirectory 'runtime\mpv')) -or $portableMpvFiles.Count -gt 0) {
        throw 'Portable package contains the removed external mpv runtime.'
    }
    if (-not $SkipLaunch) {
        Test-AppLaunch (Join-Path $portableDirectory 'MiruPlay.exe')
    }

    $installerTested = $false
    if (-not $SkipInstaller) {
        $installer = Start-Process -FilePath $setup.FullName -ArgumentList @(
            '/VERYSILENT',
            '/SUPPRESSMSGBOXES',
            '/NORESTART',
            '/SP-',
            "/DIR=`"$installDirectory`""
        ) -Wait -PassThru
        if ($installer.ExitCode -ne 0) { throw "Installer exited with code $($installer.ExitCode)." }
        $installedExecutable = Join-Path $installDirectory 'MiruPlay.exe'
        if (-not (Test-Path $installedExecutable)) { throw 'Silent installation did not install MiruPlay.exe.' }
        $installedDll = Join-Path $installDirectory 'MiruPlay.dll'
        if (-not (Test-Path $installedDll)) { throw 'Silent installation did not install MiruPlay.dll.' }
        $installedProductVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($installedDll).ProductVersion
        if ($installedProductVersion -notmatch $versionPattern) {
            throw "Installed MiruPlay.dll version '$installedProductVersion' does not match release version $($manifest.appVersion)."
        }
        if (-not (Test-Path (Join-Path $installDirectory 'runtime\libmpv\libmpv-2.dll')) -or
        -not (Test-Path (Join-Path $installDirectory 'runtime\libmpv\aes67_tx_ffi.dll'))) { throw 'Silent installation did not install the AES67 libmpv runtime.' }
        if (-not (Test-Path (Join-Path $installDirectory 'runtime\sdl3\SDL3.dll'))) { throw 'Silent installation did not install the SDL3 runtime.' }
        if (-not (Test-Path (Join-Path $installDirectory 'runtime\shaders\anime4k\Anime4K_Clamp_Highlights.glsl'))) { throw 'Silent installation did not install the Anime4K shaders.' }
        if (-not (Test-Path (Join-Path $installDirectory 'integrations\netease-bridge\MiruPlayBridge.plugin'))) { throw 'Silent installation did not install the NetEase bridge plugin payload.' }
        $installedMpvFiles = @(Get-ChildItem $installDirectory -Filter 'mpv.exe' -File -Recurse)
        if ((Test-Path (Join-Path $installDirectory 'runtime\mpv')) -or $installedMpvFiles.Count -gt 0) {
            throw 'Installed package contains the removed external mpv runtime.'
        }
        if (-not (Test-Path (Join-Path $installDirectory 'licenses\NuGet-Packages.json'))) { throw 'Silent installation did not install third-party license metadata.' }
        if (Test-Path (Join-Path $installDirectory 'runtime\enhance')) {
            throw 'Installation must not contain runtime/enhance; the RIFE pack is a separate importable archive.'
        }
        if (Test-Path (Join-Path $installDirectory 'edition.txt')) {
            throw 'Installation must not contain edition.txt.'
        }
        if (-not $SkipLaunch) {
            Test-AppLaunch $installedExecutable
        }
        $uninstallerPath = Join-Path $installDirectory 'unins000.exe'
        if (-not (Test-Path $uninstallerPath)) { throw 'Installer did not create an uninstaller.' }
        $uninstaller = Start-Process -FilePath $uninstallerPath -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -Wait -PassThru
        if ($uninstaller.ExitCode -ne 0) { throw "Uninstaller exited with code $($uninstaller.ExitCode)." }
        if (Test-Path $installedExecutable) { throw 'Uninstall left MiruPlay.exe in the installation directory.' }
        $installerTested = $true
    }

    [pscustomobject]@{
        Version = $manifest.appVersion
        RuntimeIdentifier = $manifest.runtimeIdentifier
        Signing = $manifest.signing
        VerifiedHashes = $verifiedHashes
        PortableLaunch = -not $SkipLaunch
        InstalledLaunch = -not $SkipLaunch -and $installerTested
        InstallerTested = $installerTested
        InstallerUninstall = $installerTested
        WindowsUpdateManifest = -not $SkipInstaller
    } | ConvertTo-Json
}
finally {
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}
