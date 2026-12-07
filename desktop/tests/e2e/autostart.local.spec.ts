import { test, expect, _electron as electron } from '@playwright/test'
import { randomUUID } from 'node:crypto'
import { mkdir, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import type { App } from 'electron'
import { autostartArgument, autostartMatches, autostartName, clearAutostart, readAutostartEntries, syncAutostart } from '../../src/main/autostart'

test('toggles the actual Windows login item through Electron and preserves foreign commands', async ({}, testInfo) => {
  const directory = testInfo.outputPath('Проверка автозапуска')
  await mkdir(directory, { recursive: true })
  const fixture = join(directory, 'fixture.cjs')
  await writeFile(fixture, "require('electron').app.whenReady().then(() => {})")
  const desktop = await electron.launch({ args: ['--user-data-dir=' + join(directory, 'profile'), fixture] })
  const name = 'Svichka-Test-' + randomUUID()
  const legacyName = name + '-legacy'
  const legacyProduct = 'CodexAccountSwitcher'
  const executable = join(directory, 'Svichka.exe')
  const write = (options: Parameters<App['setLoginItemSettings']>[0]) =>
    desktop.evaluate(({ app }, options) => app.setLoginItemSettings(options), {
      ...options, name: options.name === legacyProduct ? legacyName : name
    })
  const settings = {
    readEntries: async () => (await readAutostartEntries([name, legacyName])).map(item => ({
      ...item, name: item.name === legacyName ? legacyProduct : autostartName
    })),
    setLoginItemSettings: write
  }
  try {
    expect(await readAutostartEntries([name])).toEqual([])
    await syncAutostart(settings, executable, true, true)
    expect(await autostartMatches(settings, executable, true)).toBe(true)
    await write({ path: executable, args: [autostartArgument], openAtLogin: true, enabled: false })
    await syncAutostart(settings, executable, true)
    expect(await autostartMatches(settings, executable, true)).toBe(false)
    await syncAutostart(settings, executable, true, true)
    expect(await autostartMatches(settings, executable, true)).toBe(true)
    await syncAutostart(settings, executable, false, true)
    expect(await readAutostartEntries([name])).toEqual([])

    await write({ path: executable, args: [autostartArgument, '--unrelated'], openAtLogin: true })
    await syncAutostart(settings, executable, true, true)
    await clearAutostart(settings, executable)
    await write({ name: legacyProduct, path: join(directory, 'Codex Account Switcher.exe'), args: [autostartArgument], openAtLogin: true })
    expect(await autostartMatches(settings, executable, false)).toBe(false)
    await syncAutostart(settings, executable, false, true)
    expect(await autostartMatches(settings, executable, false)).toBe(true)
    expect(await readAutostartEntries([name, legacyName])).toEqual([expect.objectContaining({ name, args: [] })])
  } finally {
    try {
      await write({ path: executable, openAtLogin: false })
      await write({ name: legacyProduct, path: executable, openAtLogin: false })
      expect(await readAutostartEntries([name, legacyName])).toEqual([])
    } finally {
      await desktop.close()
    }
  }
})
