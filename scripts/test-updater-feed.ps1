#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$PreviousArtifacts,
    [Parameter(Mandatory)] [string]$Artifacts,
    [Parameter(Mandatory)] [string]$PreviousVersion,
    [Parameter(Mandatory)] [string]$Version,
    [Parameter(Mandatory)] [string]$OutputDirectory,
    [ValidateSet("x64", "ia32")] [string]$Architecture = "x64",
    [ValidateSet("nsis", "msi", "portable")] [string]$Kind = "nsis",
    [switch]$PreviousUsesLegacyMap,
    [switch]$RequireDifferential
)
$ErrorActionPreference = "Stop"
if ($PreviousVersion -notmatch '^\d+\.\d+\.\d+$' -or $Version -notmatch '^\d+\.\d+\.\d+$') { throw "Malformed version" }
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$configuration = @{
    SWITCHER_TEST_PREVIOUS = (Resolve-Path -LiteralPath $PreviousArtifacts).Path
    SWITCHER_TEST_NEXT = (Resolve-Path -LiteralPath $Artifacts).Path
    SWITCHER_TEST_OUTPUT = (Resolve-Path -LiteralPath $OutputDirectory).Path
    SWITCHER_TEST_OLD_VERSION = $PreviousVersion
    SWITCHER_TEST_NEW_VERSION = $Version
    SWITCHER_TEST_ARCH = $Architecture
    SWITCHER_TEST_KIND = $Kind
    SWITCHER_TEST_LEGACY_MAP = [string][int]$PreviousUsesLegacyMap.IsPresent
    SWITCHER_TEST_REQUIRE_DELTA = [string][int]$RequireDifferential.IsPresent
}
$previous = @{}
try {
    foreach ($entry in $configuration.GetEnumerator()) {
        $previous[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key)
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
    Push-Location -LiteralPath (Join-Path $PSScriptRoot "../desktop")
    try {
        pnpm exec vitest run --config vitest.release.config.ts
        if ($LASTEXITCODE -ne 0) { throw "Local release transport failed." }
    } finally { Pop-Location }
} finally {
    foreach ($entry in $previous.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
}
