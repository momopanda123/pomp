[CmdletBinding()]
param([string]$Tag)

$ErrorActionPreference = 'Stop'

function Get-PompReleaseVersion([string]$ReleaseTag) {
    if ($ReleaseTag -cnotmatch '^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
        throw 'Use a stable release tag in the form vX.Y.Z.'
    }
    $version = [version]$ReleaseTag.Substring(1)
    if ($version -le [version]'0.7.8') {
        throw 'POMP 0.7.8 and earlier are outside this workflow. Select a newer release.'
    }
    return $version
}

function Get-PompReleaseAsset($Release, [string]$ReleaseTag, [string]$Name) {
    if ($Release.tag_name -cne $ReleaseTag -or $Release.draft -ne $false -or $Release.prerelease -ne $false -or -not $Release.published_at) {
        throw "$ReleaseTag is not a published stable GitHub release."
    }
    $matches = @($Release.assets | Where-Object { $_.name -ceq $Name })
    if ($matches.Count -ne 1) { throw "Expected exactly one release asset named $Name." }
    $asset = $matches[0]
    $url = "https://github.com/momopanda123/pomp/releases/download/$ReleaseTag/$Name"
    if ($asset.state -cne 'uploaded' -or $asset.size -le 0 -or $asset.digest -cnotmatch '^sha256:[a-f0-9]{64}$' -or $asset.browser_download_url -cne $url) {
        throw "Release asset $Name is not ready or lacks verified download metadata."
    }
    return $asset
}

function Assert-PompVsix([string]$Path, $Asset, [version]$Version, [string]$VsixId) {
    if ((Get-Item -LiteralPath $Path).Length -ne $Asset.size -or
        ('sha256:' + (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()) -cne $Asset.digest) {
        throw "Release asset digest or size mismatch: $($Asset.name)"
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entry = $zip.GetEntry('extension.vsixmanifest')
        if ($null -eq $entry) { throw "No extension.vsixmanifest in $($Asset.name)." }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $manifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
        $identity = $manifest.PackageManifest.Metadata.Identity
        if ($identity.Id -cne $VsixId -or $identity.Publisher -cne 'momopanda123' -or $identity.Version -cne $Version.ToString()) {
            throw "VSIX identity or version mismatch: $($Asset.name)"
        }
    } finally { $zip.Dispose() }
}

function Get-PompMarketplaceVersions([string]$InternalName) {
    $query = @{ filters = @(@{ criteria = @(@{ filterType = 7; value = "momopanda123.$InternalName" }) }); flags = 1 }
    $response = Invoke-RestMethod -Method Post -ContentType 'application/json' -Body ($query | ConvertTo-Json -Depth 8) `
        -Uri 'https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery?api-version=3.0-preview.1' -TimeoutSec 30
    $entries = @($response.results.extensions | Where-Object { $_.publisher.publisherName -ceq 'momopanda123' -and $_.extensionName -ceq $InternalName })
    if ($entries.Count -ne 1 -or -not $entries[0].versions) { throw "Cannot confirm existing Marketplace entry momopanda123.$InternalName." }
    foreach ($entry in $entries[0].versions) { [version]$entry.version }
}

function Get-PompMarketplaceAction([version]$Version, [version[]]$PublishedVersions, [string]$InternalName) {
    if ($PublishedVersions | Where-Object { $_ -gt $Version }) { throw "Marketplace entry $InternalName already has a version newer than $Version." }
    if ($PublishedVersions -contains $Version) { return 'skip' }
    return 'publish'
}

function Publish-PompMarketplace([string]$ReleaseTag) {
    $version = Get-PompReleaseVersion $ReleaseTag
    if (-not $env:GH_TOKEN) { throw 'The GitHub Actions token is required to read the release.' }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/momopanda123/pomp/releases/tags/$ReleaseTag" `
        -Headers @{ Authorization = "Bearer $env:GH_TOKEN"; Accept = 'application/vnd.github+json' } -TimeoutSec 30
    $internalNames = @{ VS2017 = 'pomp2017'; VS2019 = 'pomp2019'; VS2022 = 'pomp2022new' }
    $targets = foreach ($flavor in 'VS2017','VS2019','VS2022') {
        $manifest = Join-Path $PSScriptRoot "publishManifest.$flavor.json"
        $metadata = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
        $internalName = $internalNames[$flavor]
        if ($metadata.publisher -cne 'momopanda123' -or $metadata.identity.internalName -cne $internalName -or $metadata.private -ne $false) {
            throw "Publish manifest does not target existing public Marketplace entry momopanda123.$internalName."
        }
        $asset = Get-PompReleaseAsset $release $ReleaseTag "Pomp.$flavor-$version.vsix"
        $action = Get-PompMarketplaceAction $version @(Get-PompMarketplaceVersions $internalName) $internalName
        [pscustomobject]@{ Asset = $asset; Manifest = $manifest; Name = $internalName; Id = "Pomp.VSIX.$flavor"; Action = $action }
    }
    $pending = @($targets | Where-Object Action -eq 'publish')
    foreach ($target in $targets | Where-Object Action -eq 'skip') {
        Write-Host "Already listed: momopanda123.$($target.Name) $version. Not overwriting."
    }
    if ($pending.Count -eq 0) { return }

    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $publisher = & $vswhere -latest -products '*' -version '[18.13,)' -find 'VSSDK\VisualStudioIntegration\Tools\Bin\VsixPublisher.exe' | Select-Object -First 1
    if ($LASTEXITCODE -ne 0 -or -not $publisher) { throw 'VsixPublisher.exe from Visual Studio 18.13 or newer is required for trusted publishing.' }
    if (-not $env:ACTIONS_ID_TOKEN_REQUEST_URL -or -not $env:ACTIONS_ID_TOKEN_REQUEST_TOKEN) {
        throw 'GitHub Actions OIDC is unavailable. Check id-token: write and the trusted publishing policy.'
    }

    $temp = (New-Item -ItemType Directory -Path (Join-Path $env:RUNNER_TEMP ('pomp-marketplace-' + [guid]::NewGuid().ToString('N')))).FullName
    try {
        foreach ($target in $pending) {
            $path = Join-Path $temp $target.Asset.name
            Invoke-WebRequest -Uri $target.Asset.browser_download_url -OutFile $path -TimeoutSec 240
            Assert-PompVsix $path $target.Asset $version $target.Id
        }
        # No upload begins until every pending VSIX has passed verification.
        foreach ($target in $pending) {
            & $publisher publish -payload (Join-Path $temp $target.Asset.name) -publishManifest $target.Manifest -oidc
            if ($LASTEXITCODE -ne 0) { throw "Marketplace rejected or failed to upload $($target.Name) (exit $LASTEXITCODE). Check Publisher Portal before retrying." }
            Write-Host "Submitted momopanda123.$($target.Name) $version. Check Marketplace validation in Publisher Portal."
        }
    } finally { Remove-Item -LiteralPath $temp -Recurse -Force }
}

if ($MyInvocation.InvocationName -ne '.') { Publish-PompMarketplace $Tag }
