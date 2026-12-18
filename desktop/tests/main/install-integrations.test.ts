import { mkdtemp, mkdir, readFile, rm, symlink, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join, relative } from 'node:path'
import { afterEach, describe, expect, it } from 'vitest'
import { createIntegrationInstaller } from '../../src/main/install-integrations'

const roots: string[] = []
afterEach(async () => {
  for (const root of roots.splice(0)) await rm(root, { recursive: true, force: true })
})

async function fixture(kind: 'paseo' | 'pi') {
  const root = await mkdtemp(join(tmpdir(), 'svichka-integrations-'))
  roots.push(root)
  const local = join(root, 'local')
  const resources = join(root, 'resources')
  const home = join(root, 'home')
  const profile = join(local, 'Pi-Coding-Agent', 'profile')
  const folder = join(local, 'Svichka', 'integrations', 'packages', kind)
  const source = join(resources, 'integrations', kind)
  const programFiles = join(root, 'Program Files')
  const pi = join(local, 'Pi-Coding-Agent', 'pi.cmd')
  const paseo = join(programFiles, 'Paseo', 'resources', 'bin', 'paseo.cmd')
  for (const dir of [source, home, profile, join(programFiles, 'Paseo', 'resources', 'bin')])
    await mkdir(dir, { recursive: true })
  await writeFile(pi, '')
  await writeFile(paseo, '')
  const piSettings = join(profile, 'settings.json')
  const paseoConfig = join(home, 'config.json')
  await writeFile(piSettings, JSON.stringify({ packages: ['npm:existing'] }))
  await writeFile(paseoConfig, JSON.stringify({ pluginsEnabled: true, plugins: {} }))
  await writeFile(join(source, 'package.json'), JSON.stringify({ name: 'svichka-' + kind, version: '4.2.0' }))
  await writeFile(join(source, 'index.js'), 'initial')
  const changes: string[] = []
  const behavior = { fail: false }
  const install = createIntegrationInstaller({
    resources,
    local,
    programFiles,
    home,
    async run(executable, args) {
      expect(executable).toBe(kind === 'paseo' ? paseo : pi)
      const action = args.find((arg) => ['install', 'remove', 'reload', 'enable'].includes(arg))
      if (action) changes.push(action)
      if (action && behavior.fail) throw new Error('private command output')
      if (executable === paseo) {
        expect(args).toContain(home)
        const state = JSON.parse(await readFile(paseoConfig, 'utf8'))
        if (action === 'install') {
          expect(args).toContain(folder)
          state.plugins.svichka = { source: 'directory', path: folder, enabled: true }
        }
        if (action === 'remove') delete state.plugins.svichka
        if (action) await writeFile(paseoConfig, JSON.stringify(state))
        return JSON.stringify(state.plugins.svichka ? [{ id: 'svichka', path: folder, status: 'running' }] : [])
      }
      expect(args).toEqual([action, folder])
      await writeFile(
        piSettings,
        JSON.stringify({ packages: ['npm:existing', ...(action === 'install' ? [relative(profile, folder)] : [])] })
      )
      return ''
    }
  })
  return { install, folder, piSettings, paseoConfig, source, changes, behavior, root, pi }
}

describe('local integration packages', () => {
  for (const kind of ['pi', 'paseo'] as const) {
    it(kind + ' installs once, upgrades managed files and removes only its own registration', async () => {
      const f = await fixture(kind)
      await f.install(kind, 'install')
      await f.install(kind, 'install')
      expect(f.changes).toEqual(['install'])
      await writeFile(join(f.source, 'index.js'), 'upgrade')
      await f.install(kind, 'install')
      expect(await readFile(join(f.folder, 'index.js'), 'utf8')).toBe('upgrade')
      await f.install(kind, 'remove')
      await f.install(kind, 'remove')
      expect(f.changes).toEqual(kind === 'pi' ? ['install', 'remove'] : ['install', 'reload', 'remove'])
      await expect(readFile(join(f.folder, 'index.js'))).rejects.toMatchObject({ code: 'ENOENT' })
      expect(JSON.parse(await readFile(f.piSettings, 'utf8')).packages).toEqual(['npm:existing'])
    })
    it(kind + ' refuses an unmanaged directory or manual changes', async () => {
      const f = await fixture(kind)
      await mkdir(f.folder, { recursive: true })
      await writeFile(join(f.folder, 'note'), 'mine')
      await expect(f.install(kind, 'install')).rejects.toThrow('studio.integrationConflict')
      expect(await readFile(join(f.folder, 'note'), 'utf8')).toBe('mine')
      const g = await fixture(kind)
      await g.install(kind, 'install')
      await writeFile(join(g.folder, 'index.js'), 'edited')
      await expect(g.install(kind, 'remove')).rejects.toThrow('studio.integrationConflict')
      expect(await readFile(join(g.folder, 'index.js'), 'utf8')).toBe('edited')
      expect(g.changes).toEqual(['install'])
    })
  }
  it('refuses disabled plugins and name collisions without enabling anything', async () => {
    const f = await fixture('paseo')
    await writeFile(f.paseoConfig, '{}')
    await expect(f.install('paseo', 'install')).rejects.toThrow('studio.integrationDisabled')
    await writeFile(
      f.paseoConfig,
      JSON.stringify({ pluginsEnabled: true, plugins: { svichka: { source: 'npm', path: 'foreign' } } })
    )
    for (const action of ['install', 'remove'] as const)
      await expect(f.install('paseo', action)).rejects.toThrow('studio.integrationConflict')
    expect(f.changes).toHaveLength(0)
  })
  it('refuses a Pi package under another path and links to external directories', async () => {
    const f = await fixture('pi')
    await writeFile(f.piSettings, JSON.stringify({ packages: [f.source] }))
    await expect(f.install('pi', 'install')).rejects.toThrow('studio.integrationConflict')
    const g = await fixture('pi')
    await mkdir(join(g.folder, '..'), { recursive: true })
    await symlink(g.source, g.folder, 'junction')
    await expect(g.install('pi', 'install')).rejects.toThrow('studio.integrationConflict')
    expect(await readFile(join(g.source, 'index.js'), 'utf8')).toBe('initial')
  })
  it('sanitizes CLI errors and restores previous files after a failed reload', async () => {
    const f = await fixture('paseo')
    await f.install('paseo', 'install')
    await writeFile(join(f.source, 'index.js'), 'next')
    f.behavior.fail = true
    await expect(f.install('paseo', 'install')).rejects.toThrow(/^studio\.integrationFailed$/)
    expect(await readFile(join(f.folder, 'index.js'), 'utf8')).toBe('initial')
  })
  it('reports the missing launcher without placing files', async () => {
    const f = await fixture('pi')
    await rm(f.pi)
    await expect(f.install('pi', 'install')).rejects.toThrow('studio.integrationUnavailable')
    await expect(readFile(join(f.folder, 'index.js'))).rejects.toMatchObject({ code: 'ENOENT' })
  })
})
