#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$StageRoot = (Join-Path $env:SystemDrive ("codex-build\stage-" + (Get-Date -Format "yyyyMMdd-HHmmss"))),
    [string]$OutputDirectory,
    [switch]$AllowUnsigned,
    [switch]$SignUpdateMetadata,
    [string]$MetadataKey = (Join-Path $env:USERPROFILE '.codex\secrets\switcher-release-signing\updates-ed25519.dpapi')
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ($StageRoot -match "[^\x00-\x7F]") {
    throw "StageRoot must contain ASCII characters only: $StageRoot"
}
if (Test-Path -LiteralPath $StageRoot) {
    if (@(Get-ChildItem -LiteralPath $StageRoot -Force).Count -gt 0) {
        throw "StageRoot must be empty or absent: $StageRoot"
    }
} else {
    New-Item -ItemType Directory -Path $StageRoot -Force | Out-Null
}

function Copy-SourceTree {
    param(
        [Parameter(Mandatory)] [string]$Source,
        [Parameter(Mandatory)] [string]$Destination,
        [Parameter(Mandatory)] [string[]]$ExcludedDirectoryNames
    )

    [IO.Directory]::CreateDirectory($Destination) | Out-Null
    foreach ($item in Get-ChildItem -LiteralPath $Source -Force) {
        $target = Join-Path $Destination $item.Name
        if ($item.PSIsContainer) {
            if ($item.Name -notin $ExcludedDirectoryNames -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                Copy-SourceTree -Source $item.FullName -Destination $target -ExcludedDirectoryNames $ExcludedDirectoryNames
            }
        } else {
            Copy-Item -LiteralPath $item.FullName -Destination $target -Force
        }
    }
}

function Invoke-Checked {
    param(
        [Parameter(Mandatory)] [string]$FailureMessage,
        [Parameter(Mandatory)] [scriptblock]$Command
    )

    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw $FailureMessage
    }
}

$releaseHashes = @{}
function Get-ReleaseSha256 {
    param([Parameter(Mandatory)] [string]$Path)
    if ($releaseHashes.ContainsKey($Path)) { return $releaseHashes[$Path] }
    # Large sequential reads avoid thousands of small I/O requests on HDD stages.
    $stream = [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read,
        [IO.FileShare]::Read, 8388608, [IO.FileOptions]::SequentialScan)
    try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
    $releaseHashes[$Path] = $digest
    return $digest
}

$backendSource = Join-Path $root "codex-account-switcher"
$desktopSource = Join-Path $root "desktop"
$backendStage = Join-Path $StageRoot "codex-account-switcher"
$desktopStage = Join-Path $StageRoot "desktop"
$version = (Get-Content -LiteralPath (Join-Path $desktopSource "package.json") -Raw | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid desktop version" }

Copy-SourceTree -Source $backendSource -Destination $backendStage -ExcludedDirectoryNames @("bin", "obj", ".vs")
Copy-SourceTree -Source $desktopSource -Destination $desktopStage -ExcludedDirectoryNames @("node_modules", "out", "release", "test-results", "playwright-report", "bin", "obj")
foreach ($plugin in "paseo", "pi") {
    Copy-SourceTree -Source (Join-Path $root $plugin) -Destination (Join-Path $StageRoot $plugin) -ExcludedDirectoryNames @("node_modules", "out", "test-results", "bin", "obj")
}
$companionStage = New-Item -ItemType Directory -Path (Join-Path $StageRoot "companion") -Force
foreach ($file in "catalog.json", "service.py", "test_service.py", "Dockerfile", ".dockerignore", "compose.yaml") {
    Copy-Item -LiteralPath (Join-Path $root "companion/$file") -Destination $companionStage.FullName
}
Copy-Item -LiteralPath (Join-Path $root "LICENSE") -Destination (Join-Path $StageRoot "LICENSE")
Copy-Item -LiteralPath (Join-Path $root "codex-reset-announcements.json") -Destination (Join-Path $StageRoot "codex-reset-announcements.json")
Copy-Item -LiteralPath (Join-Path $root "codex-compatibility.json") -Destination (Join-Path $StageRoot "codex-compatibility.json")
New-Item -ItemType Directory -Path (Join-Path $StageRoot "scripts") -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "test-local.ps1") -Destination (Join-Path $StageRoot "scripts")
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "make-switcher-update.mjs") -Destination (Join-Path $StageRoot "scripts")

Push-Location $desktopStage
try {
    Invoke-Checked -FailureMessage "pnpm install failed." -Command { pnpm install --frozen-lockfile }
    Invoke-Checked -FailureMessage "Required local tests or the Electron build failed." -Command { pnpm build }
} finally {
    Pop-Location
}

$backendTargets = [ordered]@{
    x64  = "win-x64"
    ia32 = "win-x86"
}
foreach ($entry in $backendTargets.GetEnumerator()) {
    $backendArtifact = Join-Path $StageRoot ("artifacts\backend\" + $entry.Key)
    Invoke-Checked -FailureMessage "Backend publish failed for $($entry.Value)." -Command {
        dotnet publish (Join-Path $backendStage "codex-account-switcher.csproj") `
            --configuration Release `
            --runtime $entry.Value `
            --self-contained true `
            -p:PublishSingleFile=true `
            -p:DebugType=None `
            -p:DebugSymbols=false `
            --output $backendArtifact `
            --verbosity minimal
    }
}

Push-Location $desktopStage
try {
    Invoke-Checked -FailureMessage "NSIS packaging failed." -Command {
        pnpm exec electron-builder --win nsis --x64 --ia32 --publish never
    }
    # WiX uses one toolset lock. On a slow disk, concurrent MSI builds can
    # exhaust its retry window; package the already-built architectures serially.
    Invoke-Checked -FailureMessage "x64 MSI packaging failed." -Command {
        pnpm exec electron-builder --prepackaged release/win-unpacked --win msi --x64 --publish never
    }
    Invoke-Checked -FailureMessage "x86 MSI packaging failed." -Command {
        pnpm exec electron-builder --prepackaged release/win-ia32-unpacked --win msi --ia32 --publish never
    }
} finally {
    Pop-Location
}

$stageRelease = Join-Path $desktopStage "release"
$requiredPackages = @(
    "Svichka-${version}-Setup.exe",
    "Svichka-${version}-x64-Setup.exe",
    "Svichka-${version}-ia32-Setup.exe",
    "Svichka-${version}-x64-Setup.msi",
    "Svichka-${version}-ia32-Setup.msi"
)
foreach ($name in $requiredPackages) {
    if (-not (Test-Path -LiteralPath (Join-Path $stageRelease $name))) {
        throw "Required Windows package was not produced: $name"
    }
}

$unpackedByArchitecture = [ordered]@{
    x64  = Join-Path $stageRelease "win-unpacked"
    ia32 = Join-Path $stageRelease "win-ia32-unpacked"
}
foreach ($entry in $unpackedByArchitecture.GetEnumerator()) {
    foreach ($relativeExecutable in "Svichka.exe", "resources\backend\Svichka.Worker.exe") {
        $executable = Join-Path $entry.Value $relativeExecutable
        $versionInfo = (Get-Item -LiteralPath $executable).VersionInfo
        if ($versionInfo.ProductName -cne "Svichka" -or $versionInfo.ProductVersion -notin @($version, "$version.0")) {
            throw "Incorrect product metadata in $relativeExecutable for $($entry.Key)."
        }
    }
    $zipPath = Join-Path $stageRelease "Svichka-${version}-$($entry.Key)-Portable.zip"
    Compress-Archive -Path (Join-Path $entry.Value "*") -DestinationPath $zipPath -CompressionLevel Optimal -Force
}

$updateMetadata = Join-Path $stageRelease "latest.yml"
if (-not (Test-Path -LiteralPath $updateMetadata)) {
    throw "Updater metadata latest.yml was not produced."
}
$requiredBlockMaps = @(
    "Svichka-${version}-Setup.exe.blockmap",
    "Svichka-${version}-x64-Setup.exe.blockmap",
    "Svichka-${version}-ia32-Setup.exe.blockmap"
)
foreach ($name in $requiredBlockMaps) {
    if (-not (Test-Path -LiteralPath (Join-Path $stageRelease $name))) {
        throw "Required updater blockmap was not produced: $name"
    }
}

$signedFiles = @(
    $requiredPackages | ForEach-Object { Join-Path $stageRelease $_ }
) + @(
    foreach ($suffix in '', 'x64-', 'ia32-') {
        Join-Path $stageRelease "Svichka-${version}-${suffix}Setup.__uninstaller.exe.verify.exe"
    }
) + @(
    $unpackedByArchitecture.Values | ForEach-Object {
        Get-ChildItem -LiteralPath $_ -Filter "*.exe" -File -Recurse | Select-Object -ExpandProperty FullName
    }
)
$signatureResults = @($signedFiles | ForEach-Object {
    $result = Get-AuthenticodeSignature -LiteralPath $_
    $releasePrefix = $stageRelease.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    [pscustomobject]@{
        File = $_.Substring($releasePrefix.Length)
        Status = [string]$result.Status
        Publisher = if ($result.SignerCertificate) { $result.SignerCertificate.GetNameInfo("SimpleName", $false) } else { $null }
    }
})
$unsignedFiles = @($signatureResults | Where-Object Status -eq "NotSigned")
$invalidSignatures = @($signatureResults | Where-Object {
    if ($_.Status -eq "NotSigned") { return -not $AllowUnsigned }
    return $_.Status -ne "Valid" -or $_.Publisher -cne "SignPath Foundation"
})
if ($invalidSignatures.Count -gt 0) {
    $summary = ($invalidSignatures | ForEach-Object { "$($_.File): $($_.Status)" }) -join "; "
    throw "Unexpected Windows signature or publisher: $summary"
}

$updateBuilder = Join-Path $PSScriptRoot "make-switcher-update.mjs"
$assetJson = & node $updateBuilder $desktopStage $stageRelease $version maps
if ($LASTEXITCODE -ne 0) { throw "Could not create update block maps." }
$rangeMaps = @($assetJson | ConvertFrom-Json | Where-Object { $_.blockMap } | ForEach-Object { $_.blockMap.name })
$verifiedManifest = @()
$signMode = if ($unsignedFiles.Count) { "sign-unsigned" } else { "sign" }
[IO.File]::WriteAllText((Join-Path $StageRoot 'update-sign-mode.txt'), $signMode)
if ($SignUpdateMetadata -or -not $AllowUnsigned -or ($unsignedFiles.Count -eq 0 -and (Test-Path -LiteralPath $MetadataKey))) {
    if (-not (Test-Path -LiteralPath $MetadataKey -PathType Leaf)) { throw "No DPAPI-protected release manifest key." }
    $key = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($MetadataKey), $null, "CurrentUser")
    try {
        [Convert]::ToBase64String($key) | & node $updateBuilder $desktopStage $stageRelease $version $signMode | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not sign update metadata." }
    } finally { [Array]::Clear($key) }
    $verifiedManifest = @("switcher-updates.json")
}
$output = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $desktopSource "release" }
New-Item -ItemType Directory -Path $output -Force | Out-Null
$knownReleasePatterns = @(
    "Svichka-*-Setup.exe",
    "Svichka-*-Setup.exe.blockmap",
    "Svichka-*-Setup.msi",
    "Svichka-*-Portable.zip",
    "Svichka-*-paseo.zip",
    "Svichka-*-pi.zip",
    "latest.yml",
    "Svichka-*.range.blockmap",
    "switcher-updates.json",
    "SHA256SUMS.txt"
)
foreach ($pattern in $knownReleasePatterns) {
    Get-ChildItem -LiteralPath $output -Filter $pattern -File -ErrorAction SilentlyContinue | Remove-Item -Force
}

$pluginArchives = foreach ($plugin in "paseo","pi") {
    $archive = "Svichka-$version-$plugin.zip"
    $folder = Join-Path $StageRoot "artifacts/integrations/$plugin"
    foreach ($arch in $unpackedByArchitecture.Values) {
        $included = Join-Path $arch "resources/integrations/$plugin/package.json"
        if ((Get-Content -LiteralPath $included -Raw | ConvertFrom-Json).version -ne $version) { throw "Missing or incompatible $plugin package." }
    }
    Compress-Archive -LiteralPath $folder -DestinationPath (Join-Path $stageRelease $archive) -Force
    $archive
}
$releaseAssetNames = @($pluginArchives) + @($requiredPackages) + @($requiredBlockMaps) + $rangeMaps + $verifiedManifest + @(
    "Svichka-${version}-x64-Portable.zip",
    "Svichka-${version}-ia32-Portable.zip",
    "latest.yml"
)
$publishedAssets = @()
foreach ($name in $releaseAssetNames) {
    $destination = Join-Path $output $name
    Copy-Item -LiteralPath (Join-Path $stageRelease $name) -Destination $destination -Force
    $publishedAssets += $destination
}

$checksumPath = Join-Path $output "SHA256SUMS.txt"
$checksumLines = $publishedAssets | Sort-Object { Split-Path $_ -Leaf } | ForEach-Object {
    $digest = Get-ReleaseSha256 -Path $_
    "$($digest.ToLowerInvariant())  $(Split-Path $_ -Leaf)"
}
[IO.File]::WriteAllLines($checksumPath, $checksumLines, [Text.UTF8Encoding]::new($false))
$publishedAssets += $checksumPath

& (Join-Path $root "scripts\security\audit-release.ps1") `
    -FixtureMode `
    -ArtifactPaths @($publishedAssets + $unpackedByArchitecture.Values)

[pscustomobject]@{
    Assets = @($publishedAssets | ForEach-Object {
        $digest = Get-ReleaseSha256 -Path $_
        [pscustomobject]@{
            File = $_
            Sha256 = $digest
        }
    })
    Authenticode = if ($unsignedFiles.Count -eq 0) { "Valid" } elseif ($unsignedFiles.Count -eq $signatureResults.Count) { "NotSigned" } else { "Mixed" }
    SignatureFiles = $signatureResults
    SignedUpdateManifest = ($verifiedManifest.Count -gt 0)
    ReleaseReady = ($verifiedManifest.Count -gt 0)
    StageRoot = $StageRoot
    Published = $false
} | ConvertTo-Json -Depth 5
