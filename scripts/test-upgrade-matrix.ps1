[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$PreviousNsisInstaller,
    [Parameter(Mandatory)] [string]$CurrentNsisInstaller,
    [string]$InstallDirectory = (Join-Path $env:SystemDrive "codex-build\cas-upgrade-test")
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

foreach ($path in @($PreviousNsisInstaller, $CurrentNsisInstaller)) {
    if ([IO.Path]::GetExtension($path) -ne ".exe") {
        throw "This harness accepts NSIS EXE installers only. Test the legacy v1 MSI in an isolated VM."
    }
}
$safeRoot = [IO.Path]::GetFullPath((Join-Path $env:SystemDrive "codex-build"))
$target = [IO.Path]::GetFullPath($InstallDirectory)
if (-not $target.StartsWith($safeRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "InstallDirectory must remain under $safeRoot"
}
if (Test-Path -LiteralPath $target) { throw "InstallDirectory already exists: $target" }

# A different target directory is not sufficient isolation from a registered app.
$installerId = '46496e38-c773-566c-b0c4-a8505306ddae'
$registryPaths = foreach ($hive in 'HKCU:', 'HKLM:') {
    foreach ($branch in 'Software', 'Software\WOW6432Node') {
        foreach ($key in $installerId, "{$installerId}") {
            Join-Path $hive "$branch\Microsoft\Windows\CurrentVersion\Uninstall\$key"
        }
    }
}
if ($registryPaths | Where-Object { Test-Path -LiteralPath $_ }) {
    throw 'An existing installation shares the NSIS identity. Use an isolated Windows test environment.'
}

$userData = Join-Path $env:APPDATA "codex-account-switcher-desktop"
New-Item -ItemType Directory -Path $userData -Force | Out-Null
$sentinel = Join-Path $userData ("upgrade-preservation-" + [guid]::NewGuid().ToString("N") + ".txt")
Set-Content -LiteralPath $sentinel -Value "preserve" -Encoding ASCII

try {
    foreach ($installer in @($PreviousNsisInstaller, $CurrentNsisInstaller)) {
        $resolved = (Resolve-Path -LiteralPath $installer).Path
        $process = Start-Process -FilePath $resolved -ArgumentList @("/S", "/D=$target") -PassThru -Wait -WindowStyle Hidden
        if ($process.ExitCode -ne 0) { throw "Installer failed with exit code $($process.ExitCode): $resolved" }
        if (-not (Test-Path -LiteralPath $sentinel)) { throw "Upgrade removed Electron user data." }
    }

    $application = Join-Path $target "Svichka.exe"
    $backend = Join-Path $target "resources\backend\Svichka.Worker.exe"
    if (-not (Test-Path -LiteralPath $application)) { throw "Upgraded application is missing." }
    if (-not (Test-Path -LiteralPath $backend)) { throw "Upgraded backend is missing." }
    foreach ($legacyFile in @('Codex Account Switcher.exe', 'Uninstall Codex Account Switcher.exe', 'resources\backend\CodexAccountSwitcher.exe')) {
        if (Test-Path -LiteralPath (Join-Path $target $legacyFile)) { throw "Legacy executable remained after upgrade: $legacyFile" }
    }
    $registrations = @($registryPaths | Where-Object { Test-Path -LiteralPath $_ } | ForEach-Object { Get-ItemProperty -LiteralPath $_ })
    if ($registrations.Count -ne 1 -or $registrations[0].DisplayName -notmatch '^Svichka(?: |$)') {
        throw "Expected one Svichka installation registration."
    }
    [pscustomobject]@{
        Upgrade = "passed"
        ProductName = (Get-Item -LiteralPath $application).VersionInfo.ProductName
        BackendProductVersion = (Get-Item -LiteralPath $backend).VersionInfo.ProductVersion
        InstallationCount = $registrations.Count
        UserDataPreserved = $true
    } | ConvertTo-Json
} finally {
    $uninstaller = Join-Path $target "Uninstall Svichka.exe"
    if (-not (Test-Path -LiteralPath $uninstaller)) {
        $uninstaller = Join-Path $target "Uninstall Codex Account Switcher.exe"
    }
    if (Test-Path -LiteralPath $uninstaller) {
        $process = Start-Process -FilePath $uninstaller -ArgumentList "/S" -PassThru -Wait -WindowStyle Hidden
        if ($process.ExitCode -ne 0) { Write-Warning "Test uninstaller returned $($process.ExitCode)." }
    }
    Remove-Item -LiteralPath $sentinel -Force -ErrorAction SilentlyContinue
}
