#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PreviousRelease,
    [Parameter(Mandatory)][string]$CandidateRelease,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('2.3.1', '2.3.2')][string]$PreviousVersion = '2.3.2',
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$CandidateVersion = '3.1.0'
)

$ErrorActionPreference = 'Stop'
$PreviousRelease = (Resolve-Path -LiteralPath $PreviousRelease).ProviderPath
$CandidateRelease = (Resolve-Path -LiteralPath $CandidateRelease).ProviderPath
$null = New-Item -ItemType Directory -Path $OutputDirectory
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath

function Assert-Result([bool]$Condition, [string]$Failure) {
    if (-not $Condition) { throw $Failure }
}

function Start-TestBackend([string]$Executable, [string]$Mode, [string]$DataDirectory, [string]$CodexDirectory) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable, $Mode)
    $info.WorkingDirectory = Split-Path -Parent $Executable
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $info.Environment['CODEX_HOME'] = $CodexDirectory
    $info.Environment['CODEX_SWITCHER_DATA_DIR'] = $DataDirectory
    $info.Environment.Remove('CODEX_REMOTE_API_TOKEN') | Out-Null
    [Diagnostics.Process]::Start($info)
}

function Finish-TestBackend([Diagnostics.Process]$Process) {
    try {
        $Process.StandardInput.Close()
        Assert-Result ($Process.WaitForExit(20000)) 'Test backend did not exit'
        Assert-Result ($Process.ExitCode -eq 0) "Test backend exited with code $($Process.ExitCode)"
    } finally {
        if (-not $Process.HasExited) { $Process.Kill() }
        $Process.Dispose()
    }
}

function Invoke-TestBridge([Diagnostics.Process]$Process, [string]$Command, [hashtable]$Payload = @{}) {
    # Do not call captureProfile or switchProfile. Both can restart the real Codex process.
    $id = [Guid]::NewGuid().ToString('N')
    $Process.StandardInput.WriteLine((@{ id = $id; command = $Command; payload = $Payload } | ConvertTo-Json -Compress))
    $Process.StandardInput.Flush()
    $read = $Process.StandardOutput.ReadLineAsync()
    Assert-Result ($read.Wait(20000)) "Bridge timeout for $Command"
    Assert-Result ([bool]$read.Result) "No bridge reply for $Command"
    $reply = $read.Result | ConvertFrom-Json
    Assert-Result ($reply.id -eq $id -and $reply.ok) "Bridge failed for $Command"
    $reply.data
}

function Get-TreeHashes([string]$Root) {
    Get-ChildItem -LiteralPath $Root -Recurse -File |
        Get-FileHash |
        ForEach-Object { "$([IO.Path]::GetRelativePath($Root, $_.Path)) $($_.Hash)" } |
        Sort-Object
}

$candidateExecutable = if ([version]$CandidateVersion -ge [version]'3.1.2') { 'Svichka.Worker.exe' } else { 'CodexAccountSwitcher.exe' }
$results = foreach ($architecture in 'win-unpacked', 'win-ia32-unpacked') {
    $backendPath = "$architecture/resources/backend"
    $legacy = (Resolve-Path -LiteralPath (Join-Path $PreviousRelease "$backendPath/CodexAccountSwitcher.exe")).ProviderPath
    $candidate = (Resolve-Path -LiteralPath (Join-Path $CandidateRelease "$backendPath/$candidateExecutable")).ProviderPath
    $fixture = Join-Path $OutputDirectory $architecture
    $codex = Join-Path $fixture 'codex'
    $data = Join-Path $fixture 'switcher'
    $null = New-Item -ItemType Directory -Path $codex, $data, (Join-Path $codex 'sessions')
    Set-Content -LiteralPath (Join-Path $codex 'auth.json') -Value '{"OPENAI_API_KEY":"synthetic-migration-fixture"}'
    Set-Content -LiteralPath (Join-Path $codex 'config.toml') -Value 'cli_auth_credentials_store = "file"'
    Set-Content -LiteralPath (Join-Path $codex 'sessions/fixture.jsonl') -Value '{"type":"synthetic-migration-fixture"}'

    $old = Start-TestBackend $legacy --desktop-bridge $data $codex
    try {
        $null = Invoke-TestBridge $old setCodexHome @{ path = $codex }
        $saved = Invoke-TestBridge $old addProfile @{ displayName = 'Fixture work' }
        $unsaved = Invoke-TestBridge $old addProfile @{ displayName = 'Fixture without login' }
        $null = Invoke-TestBridge $old setLanguage @{ language = 'zh' }
        $null = Invoke-TestBridge $old setTheme @{ theme = 'dark' }
        $null = Invoke-TestBridge $old setContinueActiveChats @{ enabled = $true }
        $remote = Invoke-TestBridge $old createRemoteConnection @{
            displayName = 'Fixture webhook'; type = 'webhook'
            endpoint = 'http://127.0.0.1:65534/fixture'; token = 'synthetic-fixture-token'
        }
        $backup = Invoke-TestBridge $old createBackup

        # Version 2 uses the same DPAPI protector for backups and saved profile credentials.
        $profileRoot = Join-Path $codex '_account_profiles'
        $profile = New-Item -ItemType Directory -Path (Join-Path $profileRoot $saved.name) -Force
        Copy-Item -LiteralPath (Join-Path $backup.path 'auth.dpapi') -Destination $profile.FullName
        @{ activeProfile = $saved.name; lastSwitchUtc = [DateTimeOffset]::UtcNow.ToString('o') } |
            ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $profileRoot 'active-profile.json')
        $baseline = Invoke-TestBridge $old bootstrap
        Assert-Result ($baseline.diagnostics.backendVersion -in $PreviousVersion, "$PreviousVersion.0") "Fixture must be generated by $PreviousVersion"
        $ready = $baseline.profiles | Where-Object { $_.name -eq $saved.name }
        Assert-Result ($ready.active -and $ready.credentialStatus -eq 'ready') 'Version 2 did not recognize the fixture login'
    } finally { Finish-TestBackend $old }

    $originalDb = Join-Path $data 'switcher.db'
    $newDb = Join-Path $data 'switcher-v3.db'
    $oldDbHash = (Get-FileHash -LiteralPath $originalDb).Hash
    $codexHashes = Get-TreeHashes $codex
    Assert-Result (-not (Test-Path -LiteralPath $newDb)) 'Fixture already has a v3 database'

    Finish-TestBackend (Start-TestBackend $candidate --migrate-data $data $codex)
    Assert-Result (Test-Path -LiteralPath $newDb -PathType Leaf) 'No migrated v3 database'
    $new = Start-TestBackend $candidate --desktop-bridge $data $codex
    try {
        $state = Invoke-TestBridge $new bootstrap
        Assert-Result ($state.diagnostics.backendVersion -in $CandidateVersion, "$CandidateVersion.0") "Candidate must be $CandidateVersion"
        Assert-Result ($state.diagnostics.codexHome -eq $codex) 'Codex Home changed'
        Assert-Result ($state.profiles.Count -eq 2 -and $state.profiles[0].name -eq $saved.name -and
            $state.profiles[1].name -eq $unsaved.name) 'Profile identity or sort order changed'
        Assert-Result ($state.profiles[0].displayName -eq $saved.displayName -and $state.profiles[0].active -and
            $state.profiles[0].credentialStatus -eq 'ready') 'Saved login or active profile was lost'
        Assert-Result ($state.profiles[1].displayName -eq $unsaved.displayName -and -not $state.profiles[1].active -and
            $state.profiles[1].credentialStatus -eq 'missing') 'Unconfigured profile changed'
        Assert-Result ($state.settings.language -eq 'zh' -and $state.settings.theme -eq 'dark' -and
            $state.settings.continueActiveChats) 'Switcher settings changed'
        $connections = @(Invoke-TestBridge $new listRemoteConnections)
        if ([version]$CandidateVersion -ge [version]'4.0.0') {
            Assert-Result ($connections.Count -eq 0) 'Legacy connection unexpectedly enabled'
        } else {
            Assert-Result ($connections.Count -eq 1 -and $connections[0].id -eq $remote.id -and
                $connections[0].hasToken) 'Legacy remote connection was lost'
        }
        $backups = @(Invoke-TestBridge $new getBackups)
        Assert-Result ($backups.Count -eq 1 -and $backups[0].id -eq (Split-Path -Leaf $backup.path) -and
            $backups[0].verified) 'Version 2 backup failed validation after migration'
    } finally { Finish-TestBackend $new }

    $migratedHash = (Get-FileHash -LiteralPath $newDb).Hash
    Finish-TestBackend (Start-TestBackend $candidate --migrate-data $data $codex)
    Assert-Result ((Get-FileHash -LiteralPath $newDb).Hash -eq $migratedHash) 'Second migration replaced the v3 database'
    Assert-Result ((Get-FileHash -LiteralPath $originalDb).Hash -eq $oldDbHash) 'Source database changed'
    Assert-Result (-not (Compare-Object $codexHashes (Get-TreeHashes $codex))) 'Files in Codex Home changed'
    [pscustomobject]@{
        architecture = $architecture
        from = $baseline.diagnostics.backendVersion
        to = $state.diagnostics.backendVersion
        profiles = $state.profiles.Count
        ready = 1
        backupsVerified = $backups.Count
        connectionsPreserved = $connections.Count
        sourceDatabaseUnchanged = $true
        codexHomeUnchanged = $true
        idempotent = $true
    }
}
$report = Join-Path $OutputDirectory 'result.json'
ConvertTo-Json -InputObject @($results) | Set-Content -LiteralPath $report
$results
