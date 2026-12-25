# Windows distribution

MiruPlay Windows publishes one desktop application and an optional, separately distributed RIFE
enhancement pack:

- **Application** (default and only installer): .NET 10 WPF app + pinned in-process libmpv + SDL3
  + pinned Anime4K Fast shaders. The installer and portable ZIP do **not** contain the RIFE pack;
  quality enhancement is off by default.
- **RIFE enhancement pack (optional)**: portable VapourSynth R73 + RIFE ncnn plugin/models +
  licenses. It is pinned by `tools/enhance/rife-enhance-manifest.json` (version, GitHub Release
  archive URL/SHA-256/size and per-file hashes). The pack is not in git and not bundled into the
  app package. Users can either download/install it from the desktop settings page or download
  the release archive themselves and import it from the same settings section:
  `%LOCALAPPDATA%\Programs\MiruPlay` is the single installation directory; the pack is installed to
  `%LOCALAPPDATA%\MiruPlay\enhance\rife`.

## Artifacts

Artifact names have no edition suffix:

- `MiruPlay-<version>-win-x64-portable.zip`: portable application with the .NET runtime, pinned
  in-process libmpv runtime, and the optional pinned SDL3 runtime for the TV-mode gamepad backend.
- `MiruPlay-<version>-win-x64-setup.exe`: per-user Inno Setup installer. It uses AppId
  `{9A0FC862-354F-4D39-958B-26DCAB4B2235}` (the former lite identity), installs to
  `%LOCALAPPDATA%\Programs\MiruPlay`, and preserves user configuration, DPAPI secrets, caches and
  `state.db` under `%LOCALAPPDATA%\MiruPlay` when uninstalled. There is no separate Full
  installer, AppId, or install directory.
- `MiruPlay-<version>-win-x64-symbols.zip`: first-party portable PDB files.
- `release-manifest.json`: build/runtime metadata, Anime4K shader provenance, signing state, mpv
  provenance and SDL3 provenance. It carries no `edition` or bundled `enhancement` object.
- `windows-update.json` (only when `-SkipInstaller` is not used): updater manifest pointing at the
  tag's `*-setup.exe` asset with size and SHA-256. Updater manifests without an `edition` field are
  accepted; legacy manifests containing an `edition` field are tolerated and ignored.
- `SHA256SUMS.txt`: SHA-256 for every release artifact and manifest.

Both application formats contain `THIRD-PARTY-NOTICES.md` and a `licenses` directory. Packaging
derives `licenses/NuGet-Packages.json` from the restored assets file, copies exact .NET/runtime
package notices, and includes the required mpv, FFmpeg, Protobuf, Apache, and MIT license texts.

### Optional RIFE enhancement pack

- Release tag: `enhance-rife-<packVersion>`; asset: `rife-<packVersion>.7z` (currently
  `enhance-rife-2026.11` / `rife-2026.11.7z`; pinned size 31,240,946 bytes, 54,260,553 bytes unpacked,
  69 files). Exact values live in `tools/enhance/rife-enhance-manifest.json`.
- Built and uploaded only by `.github/workflows/enhancement-pack.yml` from pinned upstream inputs
  using a deterministic 7z. The workflow release notes explain both the in-app download and the
  settings import flow.
- Users import the archive from the desktop settings page ("Import enhancement pack…") or click
  "Download and install" in the same section. The app verifies the pinned archive SHA-256/size, then
  extracts to a staging directory, rejects unsafe paths/unexpected/missing files, verifies every
  file hash against the embedded manifest, atomically replaces the installed copy, and runs the
  VSPipe self-test. Import errors leave any existing installation intact. Do not document manual
  extraction into the app directory.
- Legacy `MiruPlay Full` installations are not updated in place because they had a different AppId
  and directory; users can uninstall the old Full app manually. Settings, credentials, progress and
  the separately installed RIFE pack under `%LOCALAPPDATA%\MiruPlay` are unaffected.

## Build locally

Requirements: Windows 10/11, .NET 10 SDK, 7-Zip (enhancement pack builds), and Inno Setup 6. The
SDL3 runtime is downloaded on demand by `tools/Get-Sdl3Runtime.ps1` (or already present under
`runtime/sdl3`).

```powershell
winget install --id JRSoftware.InnoSetup --exact --scope user
.\tools\Publish-Release.ps1 -Version 0.2.0
.\tools\Test-ReleaseArtifacts.ps1 -ReleaseDirectory .\artifacts\release
```

`Publish-Release.ps1` emits `windows-update.json` beside the downloadable assets when the installer
is built. Its `downloadUrl` points to the tag asset for `-GitHubRepository` (default
`ModerRAS/MiruPlay-Windows`); host that JSON at a stable URL and configure the same URL in
WebControl. `-SkipInstaller` creates a portable-only build and therefore does not emit an update
manifest. The release script does not download or bundle the RIFE enhancement pack.

`Publish-Release.ps1` downloads the pinned libmpv archive only when the local runtime is missing and
verifies its hard-coded SHA-256 value before extraction. The same pattern applies to SDL3:

- Pinned runtime: **SDL 3.4.20** (2026-11-03) from `libsdl-org/SDL`, asset
  `SDL3-3.4.20-win32-x64.zip`.
- Archive SHA-256: `368bed8b24e44ad9ea372990814f2343fcfb9e468abb7f8f4a3bc146c7304752`
- Packaged file: `runtime/sdl3/SDL3.dll` (SHA-256
  `66844f10251cc1c10619ed5d8e4e3224f564900ee6d69ba87d63de782addae40`)
- When the DLL is missing, `Publish-Release.ps1` runs `tools/Get-Sdl3Runtime.ps1` and re-verifies the
  digest before publishing. Use `-SkipSdl3Download` to require a pre-existing runtime; a missing file
  then fails the build instead of silently shipping without SDL3.
- `Test-ReleaseArtifacts.ps1` requires `runtime\sdl3\SDL3.dll` in the portable ZIP, after silent
  installation, and verifies the portable digest against the `sdl3` section of
  `release-manifest.json`. It also asserts `runtime\enhance` is absent from both the portable build
  and the installed copy.

The libmpv runtime is the spatial-audio + AES67 custom build archived under
`native/runtime-dist/` (`miruplay-libmpv-spatial-0.42.0-miruplay.8.zip`: mpv
`orender-v0.8.0` with `ad_orender`, `ao_asio`, `ao_aes67`, `orender.dll` and
the three harletty decoder bridges). `Get-LibMpvRuntime.ps1` verifies the
archive and copies all 144 DLLs; `Publish-Release.ps1` verifies the
`libmpv-2.dll` and `aes67_tx_ffi.dll` hashes and the DLL count again in the
publish output. Use
`-SkipLibMpvDownload` to require an already populated `runtime/libmpv`, or
`-SkipInstaller` for a portable-only developer build.

## Signing policy

Unsigned local and CI artifacts are explicit: `release-manifest.json` contains
`"signing": "unsigned"`. A release is Authenticode-signed only when both GitHub Actions secrets are
configured:

- `WINDOWS_SIGNING_CERT_BASE64`: base64-encoded PFX certificate.
- `WINDOWS_SIGNING_CERT_PASSWORD`: PFX password.

The release script signs `MiruPlay.exe`, `MiruPlay.dll`, and the final installer with SHA-256 and
a trusted timestamp, then verifies each signature with `signtool /pa`. It never signs the
third-party mpv binary. Certificate material is written only to the runner temporary directory and
deleted after packaging.

A public production release should be treated as unsigned unless the manifest says `authenticode`.
The portable ZIP and installer always remain independently verifiable through `SHA256SUMS.txt`.

## CI and GitHub Releases

Pull requests and branch pushes run restore, warning-as-error Release build, tests, dependency
audit, and a mandatory real-mpv integration job using the pinned runtime and tracked smoke fixture.
A `v<major>.<minor>.<patch>` tag or manual workflow dispatch also builds and validates release
artifacts as a single package. Tag builds upload the verified files to the matching GitHub Release;
validation-only manual runs keep them as Actions artifacts without creating a tag or release.

### Publish from the Actions UI

`CI` exposes a manual **Publish GitHub Release** option that selects the version automatically, so
publishing needs neither a version input nor a locally created tag. It runs the same build, tests,
artifact validation and signing policy as a tag push.

1. On GitHub open **Actions → CI → Run workflow**. Choose `master`, enable `publish_release`, and
   click **Run workflow**. Leave `publish_release` off to build validation artifacts only using the
   project's currently declared version.
2. Before restore/build, `tools/Resolve-ReleaseVersion.ps1` reads `VersionPrefix` from the project
   and the newest stable `vMAJOR.MINOR.PATCH` tag from `origin`. A project version newer than that
   tag is treated as a prepared release bump and used as-is after confirming that the installer's
   `AppVersion`/`VersionNumeric` and the `Publish-Release.ps1` default all agree. Otherwise it
   advances the newest tag's patch (`v0.1.9` → `0.1.10`) and never reuses or overwrites an existing
   version. Only `master` can publish; validation builds from other refs are allowed but cannot
   create a Release.
3. `build-test`, the mandatory `libmpv-integration` job, then `package` build the installer, portable
   and symbols archives, manifests and checksums from that commit using the resolved `-Version`.
   `Test-ReleaseArtifacts.ps1` must pass before the `contents: write` publish step can run.
4. `Publish GitHub Release` creates the GitHub tag `vX.Y.Z` at the validated commit and publishes
   `MiruPlay vX.Y.Z` with generated release notes and the validated files. A failure in an earlier
   job leaves no tag or release; the manual path refuses to overwrite a tag that already exists.
5. A plain next-patch release passes the resolved version explicitly to packaging and does not
   create a version-bump commit on the protected `master` branch, so tracked version declarations
   remain at the previous values. For a higher minor/major version or to synchronize those tracked
   declarations, merge a release-prep PR first; the next trigger picks up its higher project version
   automatically without any manual version input.
   `Publish-Release.ps1` passes that resolved version to `dotnet publish` as `-p:Version=<resolved>`,
   so the shipped assembly, file metadata, window version and every public HTTP `User-Agent` report the
   resolved release version even when the declared project version still names the previous release.
   `Test-ReleaseArtifacts.ps1` verifies the packaged `MiruPlay.dll` carries the resolved version.
6. After it succeeds, verify the release page and confirm the printed `headSha` of the CI run matches
   `master`. The workflow uses the repository's normal signing-secret policy described below.
7. For a locally created annotated tag instead, `git push origin vX.Y.Z` triggers the same build and
   validation and updates the matching release, including refreshing its assets on a rerun.

`tools/Test-ReleaseArtifacts.ps1` verifies every checksum, expands and launches the portable package,
silently installs and launches the installer, closes the application through its normal WPF
lifecycle, and silently uninstalls it. GitHub-hosted Windows runners provide the clean-user
validation lane. The release job builds and validates exactly one package and never downloads the
RIFE enhancement pack.

## Release pipeline

1. **Enhancement pack release first.** `.github/workflows/enhancement-pack.yml` (tag
   `enhance-rife-<manifest.version>` or manual dispatch) rebuilds the deterministic archive from
   pinned upstream inputs, verifies it against `tools/enhance/rife-enhance-manifest.json`, and
   uploads `rife-<version>.7z` to the `enhance-rife-<version>` GitHub Release with import/download
   notes. It is a user-facing optional download, not bundled into the application release.
2. **Build the application.** On a `vX.Y.Z` tag or workflow dispatch, `.github/workflows/ci.yml`
   runs `Publish-Release.ps1 -Version <tag or automatically resolved version>` once. It produces the
   portable ZIP, symbols ZIP,
   setup EXE, `release-manifest.json`, `windows-update.json` (tag builds include the installer) and
   `SHA256SUMS.txt` for the single unified application.
3. **Validate.** `Test-ReleaseArtifacts.ps1 -ReleaseDirectory .\artifacts\release` checks hashes,
   manifests, portable launch, silent install/launch/uninstall, and verifies that no enhancement pack
   is bundled.
4. **Upload via CI only.** The workflow uploads `artifacts/release/*` as CI artifacts and the tag
   workflow creates/updates the GitHub Release from that exact directory (stale assets removed; no
   manual upload).

### Tag conventions

- Application release: `vX.Y.Z` (assets `MiruPlay-<ver>-win-x64-portable.zip`,
  `MiruPlay-<ver>-win-x64-setup.exe`, `MiruPlay-<ver>-win-x64-symbols.zip`,
  `release-manifest.json`, `windows-update.json`, `SHA256SUMS.txt`).
- Enhancement pack release: `enhance-rife-<manifest.version>` with asset
  `rife-<manifest.version>.7z`; it is the archive users import in Settings or that the in-app
  download button fetches.
