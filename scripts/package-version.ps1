function Assert-AirFlashNumericVersion {
    param([string]$Version)

    [Version]$parsed = $null
    # The same numeric value becomes MSI ProductVersion and AssemblyVersion.
    # Assembly metadata reserves 65535, so the shared build component stops at 65534.
    if ($Version -notmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z' -or
        -not [Version]::TryParse($Version, [ref]$parsed) -or
        $parsed.Major -gt 255 -or $parsed.Minor -gt 255 -or $parsed.Build -gt 65534) {
        throw 'Version must be canonical X.Y.Z within MSI and assembly limits (255.255.65534).'
    }
}

function Get-AirFlashReleaseArtifactVersion {
    param([string]$Version, [ValidateSet('stable','preview')][string]$ReleaseChannel = 'stable')

    Assert-AirFlashNumericVersion $Version
    if ($ReleaseChannel -eq 'preview') { return "$Version-rc.1" }
    return $Version
}
