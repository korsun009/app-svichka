import { expect, it, vi } from 'vitest'
import { autostartArgument, autostartName, clearAutostart, syncAutostart } from '../../src/main/autostart'
import { defaultWindowBehavior, isWindowBehavior } from '../../src/shared/contracts'

const original = 'X:\\Original\\Codex Account Switcher.exe'
const moved = 'X:\\Moved\\Codex Account Switcher.exe'
function setup(entries: { path: string; args?: string[]; scope?: 'user' | 'machine'; enabled?: boolean; name?: string }[]) {
  return {
    getLoginItemSettings: () => ({ launchItems: entries.map(e => ({
      name: autostartName, args: [autostartArgument], scope: 'user' as const, enabled: true, ...e
    })) }),
    setLoginItemSettings: vi.fn()
  }
}

it('validates startup and close preferences together and preserves the previous default behavior', () => {
  expect(defaultWindowBehavior).toEqual({ startAtLogin: false, loginMode: 'window', closeAction: 'quit' })
  expect(isWindowBehavior({ startAtLogin: true, loginMode: 'tray', closeAction: 'tray' })).toBe(true)
  expect(isWindowBehavior({ startAtLogin: true, loginMode: 'invisible', closeAction: 'tray' })).toBe(false)
  expect(isWindowBehavior({ startAtLogin: 'false', loginMode: 'window', closeAction: 'quit' })).toBe(false)
})

it('repairs the owned command after moving a portable folder and preserves an OS disable', () => {
  const app = setup([{ path: original, enabled: false }])
  syncAutostart(app, moved, true)
  expect(app.setLoginItemSettings).toHaveBeenCalledWith({
    name: autostartName, path: moved, args: [autostartArgument], openAtLogin: true, enabled: false
  })
})

it('avoids touching correct entries on startup, including user-disabled entries', () => {
  const app = setup([{ path: moved, enabled: false }])
  syncAutostart(app, moved, true)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
})

it('allows explicit enable and disable and protects another installed edition during uninstall', () => {
  const app = setup([{ path: moved, enabled: false }])
  syncAutostart(app, moved, true, true)
  expect(app.setLoginItemSettings).toHaveBeenLastCalledWith(expect.objectContaining({ enabled: true, openAtLogin: true }))
  clearAutostart(app, original)
  expect(app.setLoginItemSettings).toHaveBeenCalledTimes(1)
  clearAutostart(app, moved)
  expect(app.setLoginItemSettings).toHaveBeenLastCalledWith(expect.objectContaining({ openAtLogin: false, path: moved }))
})

it('does not remove a machine startup item, another value name, or arguments unrelated to Switcher', () => {
  const app = setup([{ path: moved, scope: 'machine' }, { path: moved, name: 'Other' }, { path: moved, args: [] }])
  clearAutostart(app, moved)
  syncAutostart(app, moved, false)
  syncAutostart(app, moved, true, true)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
})
