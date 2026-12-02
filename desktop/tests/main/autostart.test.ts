import { expect, it, vi } from 'vitest'
import { mkdtempSync, rmdirSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { autostartArgument, autostartMatches, autostartName, clearAutostart, syncAutostart } from '../../src/main/autostart'
import { defaultWindowBehavior, isWindowBehavior } from '../../src/shared/contracts'

const original = 'X:\\Original\\Svichka.exe'
const moved = 'X:\\Moved\\Svichka.exe'
function setup(entries: { path: string; args?: string[]; scope?: 'user' | 'machine'; enabled?: boolean; name?: string }[]) {
  return {
    readEntries: async () => entries.map(e => ({
      name: autostartName, args: [autostartArgument], scope: 'user' as const, enabled: true, ...e
    })),
    setLoginItemSettings: vi.fn()
  }
}

it('validates startup and close preferences together and preserves the previous default behavior', () => {
  expect(defaultWindowBehavior).toEqual({ startAtLogin: false, loginMode: 'window', closeAction: 'quit' })
  expect(isWindowBehavior({ startAtLogin: true, loginMode: 'tray', closeAction: 'tray' })).toBe(true)
  expect(isWindowBehavior({ startAtLogin: true, loginMode: 'invisible', closeAction: 'tray' })).toBe(false)
  expect(isWindowBehavior({ startAtLogin: 'false', loginMode: 'window', closeAction: 'quit' })).toBe(false)
})

it('repairs the owned command after moving a portable folder and preserves an OS disable', async () => {
  const app = setup([{ path: original, enabled: false }])
  await syncAutostart(app, moved, true)
  expect(app.setLoginItemSettings).toHaveBeenCalledWith({
    name: autostartName, path: moved, args: [autostartArgument], openAtLogin: true, enabled: false
  })
})

it('avoids touching correct entries on startup, including user-disabled entries', async () => {
  const app = setup([{ path: moved, enabled: false }])
  await syncAutostart(app, moved, true)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
})

it('replaces its legacy login item without enabling an entry disabled by Windows', async () => {
  const legacy = 'X:\\Moved\\Codex Account Switcher.exe'
  const app = setup([{ name: 'CodexAccountSwitcher', path: legacy, enabled: false }])

  await syncAutostart(app, moved, true)

  expect(app.setLoginItemSettings).toHaveBeenNthCalledWith(1, {
    name: 'Svichka', path: moved, args: [autostartArgument], openAtLogin: true, enabled: false
  })
  expect(app.setLoginItemSettings).toHaveBeenNthCalledWith(2, expect.objectContaining({
    name: 'CodexAccountSwitcher', path: legacy, openAtLogin: false
  }))
})

it('ignores a similarly named login item targeting another executable', async () => {
  const app = setup([{ name: 'CodexAccountSwitcher', path: 'X:\\Moved\\Other.exe', enabled: false }])

  await syncAutostart(app, moved, false)

  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
})

it('preserves an existing portable login item until the new edition is explicitly selected', async () => {
  const directory = mkdtempSync(join(tmpdir(), 'svichka-startup-'))
  const legacy = join(directory, 'Codex Account Switcher.exe')
  writeFileSync(legacy, '')
  try {
    const app = setup([{ name: 'CodexAccountSwitcher', path: legacy }])
    await syncAutostart(app, moved, true)
    expect(app.setLoginItemSettings).not.toHaveBeenCalled()
    await syncAutostart(app, moved, true, true)
    expect(app.setLoginItemSettings).toHaveBeenNthCalledWith(1, expect.objectContaining({ name: 'Svichka', path: moved, openAtLogin: true }))
    expect(app.setLoginItemSettings).toHaveBeenNthCalledWith(2, expect.objectContaining({ name: 'CodexAccountSwitcher', path: legacy, openAtLogin: false }))
  } finally {
    unlinkSync(legacy)
    rmdirSync(directory)
  }
})

it('allows explicit enable and disable and protects another installed edition during uninstall', async () => {
  const app = setup([{ path: moved, enabled: false }])
  await syncAutostart(app, moved, true, true)
  expect(app.setLoginItemSettings).toHaveBeenLastCalledWith(expect.objectContaining({ enabled: true, openAtLogin: true }))
  await clearAutostart(app, original)
  expect(app.setLoginItemSettings).toHaveBeenCalledTimes(1)
  await clearAutostart(app, moved)
  expect(app.setLoginItemSettings).toHaveBeenLastCalledWith(expect.objectContaining({ openAtLogin: false, path: moved }))
})

it('does not remove a machine startup item, another value name, or arguments unrelated to Switcher', async () => {
  const app = setup([{ path: moved, scope: 'machine' }, { path: moved, name: 'Other' }, { path: moved, args: [] }])
  await clearAutostart(app, moved)
  await syncAutostart(app, moved, false)
  await syncAutostart(app, moved, true, true)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
})

it('explicitly disables the owned legacy item while preserving a foreign Svichka command', async () => {
  const foreign = { path: moved, args: ['--unrelated'] }
  const legacy = { name: 'CodexAccountSwitcher', path: 'X:\\Moved\\Codex Account Switcher.exe' }
  const entries = [foreign, legacy]
  const app = setup(entries)

  await syncAutostart(app, moved, false)
  await syncAutostart(app, moved, true, true)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()

  await syncAutostart(app, moved, false, true)
  expect(app.setLoginItemSettings).toHaveBeenCalledTimes(1)
  expect(app.setLoginItemSettings).toHaveBeenCalledWith({
    name: legacy.name, path: legacy.path, args: [autostartArgument], openAtLogin: false, enabled: false
  })
  // setLoginItemSettings returns void even if Windows silently leaves the value in place.
  expect(await autostartMatches(app, moved, false)).toBe(false)
  entries.pop()
  expect(await autostartMatches(app, moved, false)).toBe(true)
})

it('leaves a foreign legacy command alone and does not count it as an enabled Switcher', async () => {
  const app = setup([{ name: 'CodexAccountSwitcher', path: 'X:\\Moved\\Other.exe' }])
  await syncAutostart(app, moved, false, true)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
  expect(await autostartMatches(app, moved, false)).toBe(true)
})
