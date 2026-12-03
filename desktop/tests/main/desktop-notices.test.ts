import { EventEmitter } from 'node:events'
import { mkdtempSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, expect, it, vi } from 'vitest'

import type { WebContents } from 'electron'
const handlers = vi.hoisted(() => new Map<string, (...args: unknown[]) => unknown>())
const windows = vi.hoisted(() => [] as { html: string; destroyed: boolean; webContents: EventEmitter }[])
vi.mock('electron', () => ({
  BrowserWindow: class {
    html = ''
    destroyed = false
    webContents = Object.assign(new EventEmitter(), { setWindowOpenHandler() {} })
    constructor() {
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

function fixture(main: () => WebContents | undefined = () => undefined) {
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
    true
  )
  cleanups.push(controller.stop)
  return { backend, updates, publish: () => publish(), controller }
}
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
it('retains a reset clicked before the renderer subscribed and only releases it to the main frame', async () => {
  const frame = {}
  const sender = { mainFrame: frame, send: vi.fn() } as unknown as WebContents
  const { backend } = fixture(() => sender)
  await vi.advanceTimersByTimeAsync(0)
  backend.invoke.mockResolvedValueOnce({ ok: true, data: { current: [{ announcement: { id: 'later', messages: { en: [] } } }] } })
  await vi.advanceTimersByTimeAsync(30000)
  windows[0].webContents.emit('will-navigate', { preventDefault() {} }, 'https://notice.invalid/open')
  await vi.advanceTimersByTimeAsync(0)
  const take = handlers.get('notices:take-reset')!
  expect(() => take({ sender, senderFrame: {} })).toThrow()
  expect(take({ sender, senderFrame: frame })).toBe('later')
  expect(take({ sender, senderFrame: frame })).toBeNull()
})
