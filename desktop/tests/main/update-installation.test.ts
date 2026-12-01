import { mkdtemp, mkdir, readFile, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { DatabaseSync } from 'node:sqlite'
import { afterEach, describe, expect, it } from 'vitest'
import {
  assertMachineNsisTarget, identifyInstallation, installerArguments, msiRemovalArguments, nsisProduct, electronMsiUpgradeCode, versionFromRegistration,
  executableName, type RegistryEntry, type Installation
} from '../../src/main/windows-installation'
import { ownedPortablePath, removeUpdateDirectory, replacePortableFiles, snapshotSwitcherDatabase } from '../../src/main/portable-update-files'

const directory = 'C:\\My custom apps\\Codex Account Switcher'
const executable = directory + '\\' + executableName
const msiProduct = '{2F7AC283-6559-4D5B-881D-C237E72AC3C1}'
const otherMsi = '{52444739-20BD-4F7B-A6C6-F34D5F9BABCB}'
const nsis: RegistryEntry = { key: nsisProduct, directory, scope: 'machine', msi: false, version: '3.0.0' }
const msi: RegistryEntry = { key: msiProduct, directory, scope: 'user', msi: true, version: '3.0.0.0', upgradeCode: electronMsiUpgradeCode }

describe('Windows installer identity', () => {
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
      const { rm } = await import('node:fs/promises')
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
    const restore = await replacePortableFiles(installed, incoming, rollbackDir)
    expect(await readFile(join(installed, executableName), 'utf8')).toBe('new')
    await restore()
    await restore()
    expect(await readFile(join(installed, executableName), 'utf8')).toBe('old')
    expect(await readFile(join(installed, 'personal.txt'), 'utf8')).toBe('stay')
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
