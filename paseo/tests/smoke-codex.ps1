#requires -Version 7.4
[CmdletBinding()]
param([string]$Paseo = "$env:ProgramFiles\Paseo\resources\bin\paseo.cmd")
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows -or !(Test-Path -LiteralPath $Paseo -PathType Leaf)) { throw 'Paseo for Windows is required' }
$node = (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
$base = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$root = Join-Path $base ('svichka-codex-' + [Guid]::NewGuid().ToString('N'))
$started = $false
function Get-FixturePort {
  $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
  try {
    $listener.Start()
    return $listener.LocalEndpoint.Port
  } finally { $listener.Stop() }
}
$fixture = Join-Path $root 'paseo'
$workspace = Join-Path $root 'workspace'
$worker = Join-Path $root 'synthetic-worker.mjs'
New-Item -ItemType Directory -Path $fixture,$workspace | Out-Null
Push-Location -LiteralPath $workspace
try {
  Copy-Item -LiteralPath "$PSScriptRoot/synthetic-worker.mjs" -Destination $worker
  & $node "$repo/pi/package.mjs" "$root/dist"
  if ($LASTEXITCODE) { throw 'Packaging failed' }
  # Run as a separate pwsh process. The live daemon, home and credentials stay outside the fixture.
  $env:USERPROFILE = $env:HOME = $root
  $env:LOCALAPPDATA = Join-Path $root 'AppData/Local'
  $env:APPDATA = Join-Path $root 'AppData/Roaming'
  $env:PI_CODING_AGENT_DIR = Join-Path $root 'pi'
  $env:CODEX_HOME = Join-Path $root '.codex'
  $env:PASEO_HOME = $fixture
  $env:PASEO_LISTEN = '127.0.0.1:' + (Get-FixturePort)
  $env:PASEO_RELAY_ENABLED = 'false'
  $env:PASEO_WEB_UI_ENABLED = 'false'
  $env:PATH = (Split-Path -Parent $node) + ";$env:SystemRoot\System32;$env:SystemRoot"
  $env:SVICHKA_PASEO_TOOLS = '1'
  $env:SVICHKA_PASEO_KEY = 'synthetic'
  $env:SVICHKA_PASEO_PORT = [string](Get-FixturePort)
  foreach ($name in @('PASEO_HOST','PASEO_PASSWORD','PASEO_AGENT_ID','PASEO_WORKSPACE_ID','OPENAI_API_KEY','CODEX_API_KEY','ANTHROPIC_API_KEY')) {
    [Environment]::SetEnvironmentVariable($name, $null, 'Process')
  }
  New-Item -ItemType Directory -Path $env:LOCALAPPDATA,$env:APPDATA,$env:CODEX_HOME | Out-Null
  New-Item -ItemType File -Path "$fixture/synthetic-only" | Out-Null
  @{
    pluginsEnabled = $true
    daemon = @{ listen = $env:PASEO_LISTEN; relay = @{ enabled = $false } }
    agents = @{ providers = @{ codex = @{ command = @($node, $worker) } } }
    plugins = @{ svichka = @{ source = 'directory'; path = "$root/dist/paseo"; enabled = $true } }
  } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath "$fixture/config.json" -Encoding utf8
  & $Paseo --home $fixture daemon start
  if ($LASTEXITCODE) { throw 'Fixture did not start' }
  $started = $true
  $plugins = & $Paseo --home $fixture plugin ls svichka --json | ConvertFrom-Json
  if ($LASTEXITCODE -or $plugins[0].status -ne 'running') { throw 'Plugin not running' }
  & $Paseo --home $fixture run --provider codex/gpt-5.4 --title 'Svichka smoke' --cwd $workspace --wait-timeout 35s 'synthetic-only'
  if ($LASTEXITCODE) { throw 'Synthetic turn failed' }
  $lines = Get-Content -LiteralPath "$fixture/stub-safe.log"
  $workerId = ($lines | Where-Object { $_ -match '^\d+ turn/start$' } | Select-Object -Last 1).Split(' ')[0]
  foreach ($event in @('thread/start','turn/start','tools/list 200','search-ok','generate-ok','edit-ok','audio-ok')) {
    if ($lines -notcontains "$workerId $event") { throw "Missing $event from the same worker" }
  }
  Write-Host "Worker $workerId received and completed all Svichka tools."
} finally {
  Pop-Location
  if ($started) {
    & $Paseo --home $fixture daemon stop
    if ($LASTEXITCODE) { throw 'Fixture shutdown failed' }
  }
  $actual = (Resolve-Path -LiteralPath $root).Path
  if ($actual -ne $root -or [IO.Path]::GetFileName($actual) -notmatch '^svichka-codex-[a-f0-9]{32}$') { throw 'Unexpected fixture path' }
  Remove-Item -LiteralPath $actual -Recurse -Force
}
