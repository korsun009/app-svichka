import { expect, it, vi } from 'vitest'
import { canSwitchFromTray, trayMenu, type DesktopState } from '../../src/main/tray'
import { defaultWindowBehavior, type ProfileSummary, type UpdateState } from '../../src/shared/contracts'
import { createTranslator } from '../../src/renderer/src/locales/i18n'

vi.mock('electron', () => ({ dialog: {}, Menu: {}, Tray: class {} }))

const active: ProfileSummary = { name: 'home', displayName: 'Personal', active: true, hasCredentials: true, credentialStatus: 'ready' }
const ready: ProfileSummary = { ...active, name: 'studio', displayName: 'Design &	code', active: false }
const locked: ProfileSummary = { ...ready, name: 'broken', displayName: 'Missing', credentialStatus: 'missing' }
const state: DesktopState = {
  language: 'en', theme: 'system', windowBehavior: defaultWindowBehavior,
  runtime: { state: 'running', version: null, verified: false },
  profiles: [active, ready, locked], pendingProfileLogin: false
}
const update: UpdateState = {
  supported: true, phase: 'available', currentVersion: '3.1.0', availableVersion: '3.1.1', releaseDate: null,
  downloadPercent: null, announcement: '3.1.1'
}

it.each([
  { language: 'ru', open: 'Открыть Svichka', quit: 'Завершить Svichka' },
  { language: 'en', open: 'Open Svichka', quit: 'Quit Svichka' },
  { language: 'zh', open: '打开 Svichka', quit: '退出 Svichka' }
] as const)('uses the product name in the $language tray menu', ({ language, open, quit }) => {
  const actions = {
    applyUpdate: vi.fn(), checkUpdate: vi.fn(), open: vi.fn(), quit: vi.fn(), refresh: vi.fn(), updateState: () => update
  }
  const items = trayMenu({ ...state, language }, update, false, createTranslator(language), actions, vi.fn())
  expect(items).toContainEqual({ label: open, click: actions.open })
  expect(items).toContainEqual({ label: quit, click: actions.quit })
})

it('uses an available release as the tray action and disables invalid profile candidates', () => {
  const actions = {
    applyUpdate: vi.fn(), checkUpdate: vi.fn(), open: vi.fn(), quit: vi.fn(), refresh: vi.fn(), updateState: () => update
  }
  const choose = vi.fn()
  const items = trayMenu(state, update, false, createTranslator('en'), actions, choose)
  expect(items.find(item => item.label === 'Codex is running · Personal')).toMatchObject({ enabled: false })
  expect(items.find(item => item.label === 'Update to 3.1.1')?.click).toBe(actions.applyUpdate)
  const switchMenu = items.find(item => item.label === 'Switch')
  expect(switchMenu).toMatchObject({
    enabled: true,
    submenu: [
      { label: 'Personal', checked: true, enabled: false },
      { label: 'Design && code', checked: false, enabled: true },
      { label: 'Missing', checked: false, enabled: false }
    ]
  })
  const disabled = trayMenu(state, { ...update, phase: 'handing-off' }, true, createTranslator('en'), actions, choose)
  expect(disabled.find(item => item.label === 'Switch')?.enabled).toBe(false)
  expect(disabled.find(item => item.click === actions.checkUpdate)?.enabled).toBe(false)
})

it('will not switch from the tray during login, a Codex update, or with missing credentials', () => {
  expect(canSwitchFromTray({ ...state, pendingProfileLogin: true }, ready)).toBe(false)
  expect(canSwitchFromTray({ ...state, runtime: { ...state.runtime, state: 'updating' } }, ready)).toBe(false)
  expect(canSwitchFromTray(state, locked)).toBe(false)
  expect(canSwitchFromTray(state, ready)).toBe(true)
  expect(canSwitchFromTray({ ...state, runtime: { ...state.runtime, state: 'closed' } }, active)).toBe(true)
})
