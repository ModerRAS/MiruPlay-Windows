[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [AllowEmptyString()]
    [string]$ProjectVersion,

    [AllowEmptyString()]
    [string]$LatestTag = ''
)

# A project version ahead of the newest tag is a prepared release bump; otherwise
# advance the patch of the newest released version without reusing that version.
$ErrorActionPreference = 'Stop'
$stableSemVer = '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$'
if ($ProjectVersion -notmatch $stableSemVer) {
    throw "Project version '$ProjectVersion' is not stable SemVer."
}
$declared = [version]$ProjectVersion
if ([string]::IsNullOrWhiteSpace($LatestTag)) {
    $latest = $null
} else {
    $tagText = $LatestTag.Trim() -replace '^refs/tags/', '' -replace '^v', ''
    if ($tagText -notmatch $stableSemVer) {
        throw "Latest application tag '$LatestTag' is not stable SemVer."
    }
    $latest = [version]$tagText
}
if ($null -eq $latest -or $declared -gt $latest) {
    $selected = $declared
} else {
    if ($latest.Build -ge [int]::MaxValue) {
        throw "Latest application version $LatestTag cannot be incremented."
    }
    $selected = [version]::new($latest.Major, $latest.Minor, $latest.Build + 1)
}
Write-Output "$($selected.Major).$($selected.Minor).$($selected.Build)"
