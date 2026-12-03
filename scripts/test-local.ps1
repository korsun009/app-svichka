#requires -Version 7.4
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$results = Join-Path $root ("desktop/test-results/unit-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $results | Out-Null

function Invoke-TestStep {
    param([string]$Name, [scriptblock]$Command)
    Write-Host ("=== {0} ===" -f $Name)
    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw ("{0} failed (exit {1}). Packaging stopped." -f $Name, $LASTEXITCODE)
    }
}

Invoke-TestStep "Companion queue, permissions and transport tests" {
    python -B -m unittest discover -s (Join-Path $root "companion") -p "test_*.py"
}

Invoke-TestStep "Backend unit, integration and regression tests" {
    $project = Join-Path $root "codex-account-switcher/CodexAccountSwitcher.Tests/CodexAccountSwitcher.Tests.csproj"
    dotnet test $project --configuration Release --verbosity minimal --results-directory $results --logger "trx;LogFileName=backend.trx"
}
$backendReport = [xml](Get-Content -Raw -LiteralPath (Join-Path $results "backend.trx"))
$backendCounts = $backendReport.TestRun.ResultSummary.Counters
if ([int]$backendCounts.total -eq 0 -or [int]$backendCounts.passed -ne [int]$backendCounts.total) {
    throw "Required backend tests were skipped or undiscovered. Packaging stopped."
}

Push-Location (Join-Path $root "desktop")
try {
    Invoke-TestStep "TypeScript validation" { pnpm typecheck }
    $desktopReportPath = Join-Path $results "desktop.json"
    Invoke-TestStep "Electron unit and regression tests" {
        pnpm test --allowOnly=false --reporter=default --reporter=json "--outputFile.json=$desktopReportPath"
    }
    $desktopReport = Get-Content -Raw -LiteralPath $desktopReportPath | ConvertFrom-Json
    if ($desktopReport.numTotalTests -eq 0 -or $desktopReport.numPassedTests -ne $desktopReport.numTotalTests) {
        throw "Required Electron tests were skipped or undiscovered. Packaging stopped."
    }
    Invoke-TestStep "Electron bundle for end-to-end tests" { pnpm exec electron-vite build }
    Invoke-TestStep "Required local Electron end-to-end tests" { pnpm test:e2e }
} finally {
    Pop-Location
}

Write-Host "Required local test suite passed. Unit reports: $results"
