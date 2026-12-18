import { mkdtemp, mkdir, readFile, rm, symlink, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { DatabaseSync } from 'node:sqlite'
import { createHash } from 'node:crypto'
import { afterEach, describe, expect, it } from 'vitest'
import {
  assertMachineNsisTarget, identifyInstallation, installerArguments, msiRemovalArguments, nsisProduct, electronMsiUpgradeCode, versionFromRegistration,
  assertWindowsSignature, invokeWindows, verifyWindowsExecutable, machineNsisTargetProbe, plainWindowsPathProbe,
  executableName, machineNsisPermissionsProbe, msiInstallationPathProbe, type RegistryEntry, type Installation
} from '../../src/main/windows-installation'
import { checkedTree, ownedPortablePath, removeUpdateDirectory, replacePortableFiles, snapshotSwitcherDatabase } from '../../src/main/portable-update-files'

const directory = 'C:\\My custom apps\\Codex Account Switcher'
const executable = directory + '\\' + executableName
const msiProduct = '{2F7AC283-6559-4D5B-881D-C237E72AC3C1}'
const otherMsi = '{52444739-20BD-4F7B-A6C6-F34D5F9BABCB}'
const nsis: RegistryEntry = { key: nsisProduct, directory, scope: 'machine', msi: false, version: '3.0.0' }
const msi: RegistryEntry = { key: msiProduct, directory, scope: 'user', msi: true, version: '3.0.0.0', upgradeCode: electronMsiUpgradeCode }

describe('Windows installer identity', () => {
  it('returns only the MSI directory when COM view methods emit nulls during legacy registration lookup', async () => {
    const { stdout } = await invokeWindows(String.raw`
      ${msiInstallationPathProbe}
      # Windows Installer COM emits a null object for Execute and Close.
      $installer = [pscustomobject]@{}
      $installer | Add-Member ScriptMethod ProductInfo { if ($args[1] -eq 'LocalPackage') { 'cached.msi' } }
      $installer | Add-Member ScriptMethod OpenDatabase { $this }
      $installer | Add-Member ScriptMethod OpenView {
        $view = [pscustomobject]@{ fileTable=$args[0].Contains('Component_'); fetched=$false }
        $view | Add-Member ScriptMethod Execute { return $null }
        $view | Add-Member ScriptMethod Close { return $null }
        $view | Add-Member ScriptMethod Fetch { if (!$this.fetched) { $this.fetched=$true; return $this } }
        $view | Add-Member ScriptMethod StringData {
          if ($this.fileTable) { return @('mainExecutable','component')[$args[0]-1] }
          return @('component','id')[$args[0]-1]
        }
        return $view
      }
      $installer | Add-Member ScriptMethod ComponentPath { if ($args[0] -eq 'legacy') { 'C:\Old\Codex Account Switcher.exe' } }
      ConvertTo-Json -Compress -InputObject @(Read-InstallationPath 'legacy')
      ConvertTo-Json -Compress -InputObject @(Read-InstallationPath 'missing')
    `)
    expect(stdout.trim().split(/\r?\n/).map(line => JSON.parse(line))).toEqual([['C:\\Old'], []])
  })

  it('fits a machine upgrade with long supported Windows paths and all signed digests into the UAC command', async () => {
    const { elevatedInstallerCommand } = await import('../../src/main/release-service')
    const folder = 'C:\\Users\\' + 'owner'.repeat(7) + '\\AppData\\Local\\CodexAccountSwitcher\\updates\\session-' + 'e'.repeat(32)
    const directory = 'C:\\Program Files\\' + 's'.repeat(198)
    const target = identifyInstallation(join(directory, executableName), 'x64',
      [{ ...nsis, directory, uninstaller: join(directory, 'Uninstall Svichka.exe') }])
    const packageFile = (version: string, subfolder: string, hashes: string[]) => {
      const name = `Svichka-${version}-x64-Setup.exe`
      return { path: join(folder, subfolder, name), candidate: { version, date: null,
        envelope: { schema: 1 as const, keyId: 'fixture', payload: '', signature: '' },
        asset: { name, kind: 'nsis' as const, arch: 'x64' as const, size: 2, sha256: 'f'.repeat(64), allowNotSigned: true as const,
          uninstallerHashes: hashes.map(h => h.repeat(64)) } } }
    }
    const cmd = elevatedInstallerCommand(target, packageFile('4.2.0', 'download', ['a', 'b']),
      packageFile('4.1.0', 'recovery', ['c', 'd']), folder, 'Local\\CodexSwitcherUpdate-' + '0'.repeat(32) + '-')
    expect(cmd.length).toBeLessThanOrEqual(30_000)
    const script = Buffer.from(cmd, 'base64').toString('utf16le')
    for (const digest of ['a','b','c','d']) expect(script.split(digest.repeat(64))).toHaveLength(2)
    const { spawnSync } = await import('node:child_process')
    const parsed = spawnSync(join(process.env.SystemRoot!, 'System32/WindowsPowerShell/v1.0/powershell.exe'),
      ['-NoProfile', '-NonInteractive', '-Command', '[void][ScriptBlock]::Create([Console]::In.ReadToEnd())'], { input: script, encoding: 'utf8' })
    expect(parsed.status, parsed.stderr).toBe(0)
  }, 30_000)
  it('uses the system Windows PowerShell security module for the real NotSigned result', async () => {
    const root = await mkdtemp(join(tmpdir(), 'switcher-win-signature-'))
    const path = join(root, 'unsigned.ps1')
    try {
      await writeFile(path, 'Write-Output fixture')
      await expect(verifyWindowsExecutable(path, true)).resolves.toBeDefined()
      await expect(verifyWindowsExecutable(path)).rejects.toThrow()
    } finally { await rm(root, { force: true, recursive: true }) }
  }, 30_000)
  it('enforces the Windows signature policy in the installer PowerShell process', async () => {
    const probe = (allowed: boolean) => assertWindowsSignature("'package.exe'", allowed)
    const result = await invokeWindows(`
      function Get-AuthenticodeSignature([string]$LiteralPath) {
        return [pscustomobject]@{ Status=$status; SignerCertificate=$certificate }
      }
      $certificate = New-Object PSObject
      $certificate | Add-Member ScriptMethod GetNameInfo { return $publisher }
      foreach ($status in 'Valid','NotSigned','HashMismatch','NotTrusted','UnknownError') {
        foreach ($publisher in 'SignPath Foundation','Another publisher') {
          try { ${probe(true)}; $optional = 'accept' } catch { $optional = 'reject' }
          try { ${probe(false)}; $strict = 'accept' } catch { $strict = 'reject' }
          Write-Output "$status|$publisher|$optional|$strict"
        }
      }
    `)
    for (const line of result.stdout.trim().split(/\r?\n/)) {
      const [status, publisher, optional, strict] = line.split('|')
      const trusted = status === 'Valid' && publisher === 'SignPath Foundation'
      expect([optional, strict], line).toEqual([trusted || status === 'NotSigned' ? 'accept' : 'reject', trusted ? 'accept' : 'reject'])
    }
  })
  it('keeps the unbraced NSIS machine registration and recognizes duplicate registry views', () => {
    const selected = identifyInstallation(executable, 'x64', [nsis, { ...nsis, key: nsisProduct.toUpperCase() }])
    expect(selected).toMatchObject({ directory, executable, scope: 'machine', kind: 'nsis', arch: 'x64' })
    expect(installerArguments(selected, 'C:\\downloads\\installer.exe')).toBe('/S --updated /allusers /D=' + directory)
  })

  it.each(['Uninstall Svichka.exe', 'Uninstall Codex Account Switcher.exe'])('verifies registered machine uninstaller %s', file => {
    const wrong = { ...nsis, uninstaller: 'C:\\foreign\\' + file }
    expect(() => assertMachineNsisTarget(identifyInstallation(executable, 'x64', [wrong]))).toThrow()
    const wrongName = { ...nsis, uninstaller: directory + '\\Uninstall Other.exe' }
    expect(() => assertMachineNsisTarget(identifyInstallation(executable, 'x64', [wrongName]))).toThrow()
    const correct = { ...nsis, uninstaller: directory + '\\' + file }
    const script = assertMachineNsisTarget(identifyInstallation(executable, 'x64', [correct]))
    expect(script).toContain('Get-Acl -LiteralPath')
    expect(script).toContain('Get-AuthenticodeSignature -LiteralPath')
    expect(script).toContain('ReparsePoint')
  })

  it('preflights machine folder permissions before handoff without running an installer', async () => {
    const root = await mkdtemp(join(tmpdir(), 'switcher-access-'))
    try {
      const target = identifyInstallation(join(root, executableName), 'x64',
        [{ ...nsis, directory: root, uninstaller: join(root, 'Uninstall Svichka.exe') }])
      const probe = machineNsisPermissionsProbe(target)
      expect(machineNsisTargetProbe(target)).toContain(probe)
      expect(probe).not.toContain('Get-AuthenticodeSignature')
      const script = `
        function Get-Acl([string]$LiteralPath) {
          $acl = New-Object PSObject
          $acl | Add-Member ScriptMethod GetOwner { return [pscustomobject]@{Value='S-1-5-18'} }
          $acl | Add-Member ScriptMethod GetAccessRules {
            return @([pscustomobject]@{ IdentityReference=[pscustomobject]@{Value='S-1-5-32-545'}
              FileSystemRights=[Security.AccessControl.FileSystemRights]$script:access
              AccessControlType='Allow'; PropagationFlags=0 })
          }
          return $acl
        }
        foreach ($script:access in @('ReadAndExecute','FullControl')) {
          try { ${probe}
            'ok'
          } catch { $_.Exception.Message }
        }
      `
      expect((await invokeWindows(script)).stdout.trim().split(/\r?\n/)).toEqual([
        'ok', 'Machine installation path is writable by a regular user'
      ])
    } finally { await rm(root, { force: true, recursive: true }) }
  }, 30_000)

  it('pins an unsigned machine uninstaller to the installed package and accepts the new digest only during rollback', async () => {
    const root = await mkdtemp(join(tmpdir(), 'switcher-uninstaller-'))
    const uninstaller = join(root, 'Uninstall Svichka.exe')
    const target = identifyInstallation(join(root, executableName), 'ia32', [{ ...nsis, directory: root, uninstaller }])
    const digest = (data: string) => createHash('sha256').update(data).digest('hex')
    const probe = machineNsisTargetProbe(target, [digest('old')], [digest('new')])
    const script = `
      function Get-Acl([string]$LiteralPath) {
        $acl = New-Object PSObject
        $acl | Add-Member ScriptMethod GetOwner { return [pscustomobject]@{Value='S-1-5-18'} }
        $acl | Add-Member ScriptMethod GetAccessRules { return @() }
        return $acl
      }
      function Get-AuthenticodeSignature([string]$LiteralPath) { return [pscustomobject]@{Status='NotSigned'} }
      ${plainWindowsPathProbe}
      ${probe}
      try { Assert-SwitcherNsisTarget; 'ok' } catch { $_.Exception.Message }
      try { Assert-SwitcherNsisTarget -Recovering; 'ok' } catch { $_.Exception.Message }
    `
    try {
      for (const [content, expected] of [['old', ['ok', 'ok']], ['new', ['Unknown machine uninstaller', 'ok']],
        ['other', ['Unknown machine uninstaller', 'Unknown machine uninstaller']]] as const) {
        await writeFile(uninstaller, content)
        expect((await invokeWindows(script)).stdout.trim().split(/\r?\n/)).toEqual(expected)
      }
    } finally { await rm(root, { force: true, recursive: true }) }
  }, 30_000)

  it('keeps MSI scope and refuses another MSI product family under the same path', () => {
    const selected = identifyInstallation(executable, 'ia32', [msi])
    expect(selected.kind).toBe('msi')
    expect(installerArguments(selected, 'C:\\downloads\\file.msi')).toBe(
      '/i "C:\\downloads\\file.msi" /qn /norestart ALLUSERS=2 MSIINSTALLPERUSER=1 APPLICATIONFOLDER="' + directory + '"')
    expect(installerArguments({ ...selected, scope: 'machine' }, 'C:\\downloads\\file.msi')).toContain('ALLUSERS=1 MSIINSTALLPERUSER=""')
    expect(() => identifyInstallation(executable, 'x64', [{ ...msi, upgradeCode: '{43ACA8E6-AFE3-484D-952B-C548B82E097F}' }])).toThrow()
  })

  it('refuses overlapping MSI upgrades and ambiguous current-user plus machine NSIS registrations', () => {
    expect(() => identifyInstallation(executable, 'x64', [msi, { ...msi, key: otherMsi, directory: 'C:\\Old Switcher' }])).toThrow()
    expect(() => identifyInstallation(executable, 'x64', [nsis, { ...nsis, scope: 'user' }])).toThrow()
    expect(identifyInstallation(executable, 'x64', [nsis, { ...nsis, scope: 'user', directory: 'C:\\Old Switcher' }]).kind).toBe('nsis')
  })

  it('only accepts local absolute paths and exact MSI rollback package arguments', () => {
    for (const path of ['C:relative\\' + executableName, 'C:\\..\\' + executableName, 'C:\\' + executableName,
      '\\\\server\\share\\' + executableName, 'C:\\Program Files\\' + executableName, 'C:\\alt:stream\\' + executableName]) {
      expect(() => identifyInstallation(path, 'x64', [])).toThrow()
    }
    expect(() => msiRemovalArguments(msiProduct + ' /log %APPDATA%')).toThrow()
    const rollbackMsi = 'C:\\trusted rollback\\file.msi'
    expect(msiRemovalArguments(rollbackMsi)).toBe('/x "' + rollbackMsi + '" /qn /norestart SWITCHERUPDATEROLLBACK=1')
    expect(versionFromRegistration('3.1.0.0')).toBe('3.1.0')
    expect(versionFromRegistration('3.1.0.1')).toBeNull()
    expect(versionFromRegistration('3.1.0-preview')).toBeNull()
  })
})

describe('ownership of update files', () => {
  const roots: string[] = []
  afterEach(async () => {
    for (const path of roots.splice(0)) {
      await rm(path, { recursive: true, force: true })
    }
  })

  it('keeps user data in a portable folder and restores exact old content', async () => {
    const root = await mkdtemp(join(tmpdir(), 'cas-portable-test-'))
    roots.push(root)
    const installed = join(root, 'installed')
    const incoming = join(root, 'incoming')
    const rollbackDir = join(root, 'rollback')
    for (const [dir, value] of [[installed, 'old'], [incoming, 'new']]) {
      await mkdir(join(dir, 'resources'), { recursive: true })
      await writeFile(join(dir, executableName), value)
      await writeFile(join(dir, 'resources', 'app.asar'), value)
    }
    await writeFile(join(installed, 'personal.txt'), 'stay')
    const panel = 'resources/integrations/paseo/client/panel.tsx'
    const extension = 'resources/integrations/pi/extension.mjs'
    for (const dir of [installed, incoming]) {
      await mkdir(join(dir, 'resources/integrations/paseo/client'), { recursive: true })
      await writeFile(join(dir, panel), dir === installed ? 'old' : 'new')
    }
    await mkdir(join(incoming, 'resources/integrations/pi'))
    await writeFile(join(incoming, extension), 'new')
    await writeFile(join(installed, 'resources/integrations/personal.txt'), 'keep')
    const restore = await replacePortableFiles(installed, incoming, rollbackDir)
    expect(await readFile(join(installed, panel), 'utf8')).toBe('new')
    expect(await readFile(join(installed, extension), 'utf8')).toBe('new')
    expect(await readFile(join(installed, executableName), 'utf8')).toBe('new')
    await restore()
    await restore()
    expect(await readFile(join(installed, executableName), 'utf8')).toBe('old')
    expect(await readFile(join(installed, 'personal.txt'), 'utf8')).toBe('stay')
    expect(await readFile(join(installed, panel), 'utf8')).toBe('old')
    await expect(readFile(join(installed, extension))).rejects.toMatchObject({ code: 'ENOENT' })
    expect(await readFile(join(installed, 'resources/integrations/personal.txt'), 'utf8')).toBe('keep')
  })

  it('refuses unknown integration content and nested directory junctions', async () => {
    const root = await mkdtemp(join(tmpdir(), 'cas-plugin-test-'))
    roots.push(root)
    const plugin = join(root, 'resources/integrations/pi')
    await mkdir(plugin, { recursive: true })
    await writeFile(join(root, executableName), 'exe')
    await writeFile(join(root, 'resources/app.asar'), 'app')
    await writeFile(join(plugin, 'extra.js'), 'unknown')
    await expect(checkedTree(root, true)).rejects.toThrow('Unknown file')
    await symlink(root, join(plugin, 'shared'), 'junction')
    await expect(checkedTree(root)).rejects.toThrow('Linked application directory')
  })

  it('refuses bogus owned path depths and does not erase an unowned session tree', async () => {
    expect(ownedPortablePath('Svichka.exe')).toBe(true)
    expect(ownedPortablePath('resources/backend/Svichka.Worker.exe')).toBe(true)
    for (const path of ['resources/backend/../../personal.json', 'resources/backend/user.json/extra',
      'resources/app.asar/nested/too/deep', 'resources//not-owned', 'locales/en.pak/extra', 'resources/backend/.json']) {
      expect(ownedPortablePath(path)).toBe(false)
    }
    const root = await mkdtemp(join(tmpdir(), 'cas-update-cleanup-'))
    roots.push(root)
    const unknown = join(root, 'session-' + 'a'.repeat(32))
    await mkdir(unknown)
    await writeFile(join(unknown, 'personal.txt'), 'keep')
    await expect(removeUpdateDirectory(root, unknown)).rejects.toThrow()
    expect(await readFile(join(unknown, 'personal.txt'), 'utf8')).toBe('keep')
  })

  it('takes a consistent SQLite snapshot including committed WAL data and restores it', async () => {
    const root = await mkdtemp(join(tmpdir(), 'cas-db-snapshot-'))
    roots.push(root)
    const live = join(root, 'live.db')
    const saved = join(root, 'saved.db')
    const previous = new DatabaseSync(live)
    try {
      previous.exec("PRAGMA journal_mode=WAL; CREATE TABLE settings(key TEXT); INSERT INTO settings VALUES ('old')")
      const restore = await snapshotSwitcherDatabase(live, saved)
      previous.exec("INSERT INTO settings VALUES ('new')")
      expect(previous.prepare('SELECT count(*) AS count FROM settings').get()?.count).toBe(2)
      await restore()
      expect(previous.prepare('SELECT key FROM settings').all().map(row => row.key)).toEqual(['old'])
    } finally { previous.close() }
  })
})
