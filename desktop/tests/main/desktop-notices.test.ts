import { EventEmitter } from 'node:events'
import { mkdtempSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, expect, it, vi } from 'vitest'

import type { WebContents } from 'electron'
const handlers = vi.hoisted(() => new Map<string, (...args: unknown[]) => unknown>())
const windows = vi.hoisted(() => [] as { html: string; destroyed: boolean; webContents: EventEmitter; bounds?: {height: number; width: number} }[])
vi.mock('electron', () => ({
  BrowserWindow: class {
    html = ''
    destroyed = false
    bounds?: {height: number; width: number}
    webContents = Object.assign(new EventEmitter(), { setWindowOpenHandler() {}, executeJavaScriptInIsolatedWorld: async () => 137 })
    setBounds(bounds: {height: number; width: number}) { this.bounds = bounds }
    constructor(bounds: { height: number; width: number }) {
      this.bounds = bounds
      windows.push(this)
    }
    removeMenu() {}
    async loadURL(url: string) {
      this.html = decodeURIComponent(url)
    }
    showInactive() {}
    destroy() {
      this.destroyed = true
    }
  },
  ipcMain: { handle: (name: string, handler: (...args: unknown[]) => unknown) => handlers.set(name, handler),
    removeHandler: (name: string) => handlers.delete(name) },
  screen: {
    getCursorScreenPoint: () => ({}),
    getDisplayNearestPoint: () => ({ workArea: { x: 0, y: 0, width: 1000, height: 800 } })
  }
}))
import { desktopNotices } from '../../src/main/desktop-notices'
import type { BackendClient } from '../../src/main/backend-client'
import type { UpdateManager } from '../../src/main/update-manager'

const cleanups: (() => void)[] = []
afterEach(() => {
  for (const cleanup of cleanups.splice(0).reverse()) cleanup()
  windows.length = 0
  vi.useRealTimers()
})

function fixture(main: () => WebContents | undefined = () => undefined, seconds = 20, background = true) {
  vi.useFakeTimers()
  const dir = mkdtempSync(join(tmpdir(), 'svichka-notice-test-'))
  cleanups.push(() => rmSync(dir, { recursive: true, force: true }))
  const backend = { invoke: vi.fn().mockResolvedValue({ ok: true, data: { current: [] } }) }
  let publish = () => {}
  const updates = {
    subscribe(callback: () => void) {
      publish = callback
      return () => {}
    },
    get: vi.fn(() => ({ announcement: '4.1.0', notes: 'test note' })),
    start: vi.fn().mockResolvedValue({ phase: 'error' }),
    dismiss: vi.fn().mockResolvedValue({})
  }
  const controller = desktopNotices(
    dir,
    main,
    () => 'en',
    backend as unknown as BackendClient,
    updates as unknown as UpdateManager,
    async () => {},
    background,
    () => seconds
  )
  cleanups.push(controller.stop)
  return { backend, updates, publish: () => publish(), controller }
}
it('shows one persistent GitHub outage window through retries and clears it on recovery', async () => {
  const { updates, publish } = fixture()
  const state = { announcement: '', notes: '', githubUnavailable: true }
  updates.get.mockReturnValue(state)
  publish()
  publish()
  await vi.advanceTimersByTimeAsync(61_000)
  expect(windows).toHaveLength(1)
  expect(windows[0].html).toContain('GitHub is temporarily unavailable.')
  expect(windows[0].destroyed).toBe(false)
  updates.get.mockReturnValue({ ...state, githubUnavailable: false } as typeof state)
  publish()
  expect(windows[0].destroyed).toBe(true)
})

it('keeps retry available when a desktop update cannot start', async () => {
  const { publish, updates } = fixture()
  publish()
  const popup = windows[0]
  popup.webContents.emit('will-navigate', { preventDefault() {} }, 'https://notice.invalid/update')
  await vi.advanceTimersByTimeAsync(0)
  expect(updates.start).toHaveBeenCalledOnce()
  expect(popup.destroyed).toBe(false)
  expect(popup.html).toContain('https://notice.invalid/update')
  expect(popup.html).not.toContain('test note')
})
it('expands a compact offer when a protected installation path cannot be confirmed', async () => {
  const { updates, publish } = fixture()
  updates.get.mockReturnValue({ announcement: '4.2.0', notes: '' })
  updates.start.mockResolvedValue({ phase: 'error', errorStage: 'permissions' })
  publish()
  const popup = windows[0]
  const initial = popup.bounds!.height
  popup.webContents.emit('will-navigate', { preventDefault() {} }, 'https://notice.invalid/update')
  await vi.advanceTimersByTimeAsync(0)
  expect(popup.html).toContain('Check its permissions')
  expect(popup.bounds!.height).toBeGreaterThan(initial)
})
it('keeps a full line for a retry error when an update has no release notes', async () => {
  const { updates, publish } = fixture()
  updates.get.mockReturnValue({ announcement: '4.2.0', notes: '' })
  publish()
  const popup = windows[0]
  expect(popup.bounds!.height).toBeLessThan(226)
  popup.webContents.emit('will-navigate', { preventDefault() {} }, 'https://notice.invalid/update')
  await vi.advanceTimersByTimeAsync(0)
  // Electron uses 133 px for the header, title, buttons and spacing, plus 19 px per line.
  expect(popup.bounds!.height).toBeGreaterThanOrEqual(133 + 19)
  expect(popup.destroyed).toBe(false)
  expect(popup.html).toContain('https://notice.invalid/update')
  expect(popup.html).not.toContain('<p></p>')
})
it('replaces an older visible release when a newer offer arrives', () => {
  const { updates, publish } = fixture()
  publish()
  const original = windows[0]
  updates.get.mockReturnValue({ announcement: '4.2.0', notes: 'new release' })
  publish()
  expect(original.destroyed).toBe(true)
  expect(windows.at(-1)?.html).toContain('4.2.0')
  expect(windows.at(-1)?.html).not.toContain('4.1.0')
})
it('withdraws an archived announcement and safely renders text from the feed', async () => {
  const { backend } = fixture()
  await vi.advanceTimersByTimeAsync(0)
  backend.invoke.mockResolvedValueOnce({
    ok: true,
    data: { current: [{ announcement: { id: 'reset', messages: { en: [{ text: '<b>notice</b>' }] } } }] }
  })
  await vi.advanceTimersByTimeAsync(30000)
  const popup = windows[0]
  expect(popup.html).toContain('&lt;b&gt;notice&lt;/b&gt;')
  await vi.advanceTimersByTimeAsync(30000)
  expect(popup.destroyed).toBe(true)
})
it('follows a switch ticket through draft recovery while the main window is closed', async () => {
  const { backend, controller } = fixture()
  await vi.advanceTimersByTimeAsync(0)
  backend.invoke
    .mockResolvedValueOnce({ ok: true, data: { phase: 'waiting', deadline: Date.now() + 5000, durationMs: 5000 } })
    .mockResolvedValueOnce({ ok: true, data: { phase: 'complete', availableDrafts: 2, restoredDrafts: 1 } })
  const completed = controller.watchSwitch('abc', 'Office', 'profiles.switched')
  await vi.advanceTimersByTimeAsync(0)
  expect(windows[0].html).toContain('Waiting for Codex')
  await vi.advanceTimersByTimeAsync(500)
  await completed
  expect(windows[0].html).toContain('Office')
  expect(windows[0].html).toContain('Available drafts: 2.')
  expect(windows[0].html).toContain('Restored drafts: 1.')
  expect(backend.invoke).toHaveBeenLastCalledWith('getSwitchStatus', { operationId: 'abc' })
  await vi.advanceTimersByTimeAsync(20000)
  expect(windows[0].destroyed).toBe(true)
})
it('respects disabled switch alerts when a tray request fails before receiving a ticket', () => {
  const frame = {}
  const sender = { mainFrame: frame } as unknown as WebContents
  const { controller } = fixture(() => sender)
  handlers.get('notices:set')!({ sender, senderFrame: frame }, 'switches', false)
  controller.switchFailed('Office')
  expect(windows).toHaveLength(0)
})

it('fits switch results to content, disambiguates chats and keeps expiry while expanding details', async () => {
  const { backend, controller } = fixture(undefined, 5)
  await vi.advanceTimersByTimeAsync(0)
  backend.invoke.mockResolvedValueOnce({ ok: true, data: { phase: 'incomplete', warning: 'continuationIncomplete',
    chats: [{ id: 'one-abc', title: '<Build>', state: 'sent' }, { id: 'two-abc', title: '<Build>', state: 'unavailable' }] } })
  await controller.watchSwitch('chat-switch', 'Home', 'profiles.switched')
  await vi.advanceTimersByTimeAsync(0)
  const popup = windows[0]
  expect(popup.bounds).toMatchObject({width: 300, height: 137})
  expect(popup.html).toContain('notice.invalid/details')
  expect(popup.html).not.toContain('two-abc')
  await vi.advanceTimersByTimeAsync(3000)
  popup.webContents.emit('will-navigate', { preventDefault() {} }, 'https://notice.invalid/details')
  expect(popup.html).toContain('&lt;Build&gt;')
  expect(popup.html).toContain('two-abc')
  expect(popup.html).toContain('Codex was unreachable')
  await vi.advanceTimersByTimeAsync(2000)
  expect(popup.destroyed).toBe(true)
})

it('keeps the original deadlines of two switch results while the second is queued', async () => {
  const { backend, controller } = fixture(undefined, 5)
  await vi.advanceTimersByTimeAsync(0)
  backend.invoke.mockResolvedValue({ ok: true, data: { phase: 'complete' } })
  await controller.watchSwitch('first', 'Office', 'profiles.switched')
  await vi.advanceTimersByTimeAsync(3000)
  await controller.watchSwitch('second', 'Home', 'profiles.switched')
  await vi.advanceTimersByTimeAsync(2000)
  expect(windows[0].destroyed).toBe(true)
  expect(windows[1].html).toContain('Home')
  await vi.advanceTimersByTimeAsync(2999)
  expect(windows[1].destroyed).toBe(false)
  await vi.advanceTimersByTimeAsync(1)
  expect(windows[1].destroyed).toBe(true)
})

it('releases the tray while detached observation continues updating its own window', async () => {
  const { backend, controller } = fixture()
  await vi.advanceTimersByTimeAsync(0)
  backend.invoke
    .mockResolvedValueOnce({ok: true, data: { phase: 'observing', chats: [{id:'chat', title:'Build', state:'pending'}] }})
    .mockResolvedValueOnce({ok: true, data: { phase: 'complete', chats: [{id:'chat', title:'Build', state:'alreadyStarted'}] }})
  await controller.watchSwitch('original', 'Work', 'profiles.switched')
  expect(windows[0].html).toContain('Need verification: 1')
  await vi.advanceTimersByTimeAsync(5000)
  expect(windows[0].html).toContain('Resumed on their own: 1')
  expect(windows[0].html).not.toContain('Need verification')
})
it('drops visible and queued resets and refuses a revoked destination between polls', async () => {
  const frame = {}
  const sender = { mainFrame: frame, send: vi.fn() } as unknown as WebContents
  const { backend } = fixture(() => sender)
  await vi.advanceTimersByTimeAsync(0)
  backend.invoke.mockResolvedValueOnce({ ok: true, data: { current: ['a', 'b'].map(id =>
    ({ announcement: { id, messages: { en: [{ text: id }] } } })) } })
  await vi.advanceTimersByTimeAsync(30000)
  windows[0].webContents.emit('will-navigate', { preventDefault() {} }, 'https://notice.invalid/open')
  await vi.advanceTimersByTimeAsync(0)
  expect(sender.send).not.toHaveBeenCalled()
  await vi.advanceTimersByTimeAsync(30000)
  expect(windows.every(window => window.destroyed)).toBe(true)
  expect(await handlers.get('notices:take-reset')!({ sender, senderFrame: frame })).toBeNull()
})

it('retains a reset clicked before the renderer subscribed and only releases it to the main frame', async () => {
  const frame = {}
  const sender = { mainFrame: frame, send: vi.fn() } as unknown as WebContents
  const { backend } = fixture(() => sender)
  await vi.advanceTimersByTimeAsync(0)
  backend.invoke.mockResolvedValue({ ok: true, data: { current: [{ announcement: { id: 'later', messages: { en: [] } } }] } })
  await vi.advanceTimersByTimeAsync(30000)
  windows[0].webContents.emit('will-navigate', { preventDefault() {} }, 'https://notice.invalid/open')
  await vi.advanceTimersByTimeAsync(0)
  const take = handlers.get('notices:take-reset')!
  expect(() => take({ sender, senderFrame: {} })).toThrow()
  expect(await take({ sender, senderFrame: frame })).toBe('later')
  expect(await take({ sender, senderFrame: frame })).toBeNull()
})

it('keeps test update offers and outages off the Windows desktop', async () => {
  const { updates, publish } = fixture(undefined, 20, false)
  updates.get.mockReturnValue({ announcement:'99.0.1', notes:'fixture' })
  publish()
  await vi.advanceTimersByTimeAsync(0)
  expect(windows).toHaveLength(0)
  updates.get.mockReturnValue({announcement:'',notes:'',githubUnavailable:true} as ReturnType<typeof updates.get>)
  publish()
  expect(windows).toHaveLength(0)
})
