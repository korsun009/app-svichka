import type { BrowserWindow } from 'electron'
import { beforeEach, expect, it, vi } from 'vitest'
import { registerWindowControls } from '../../src/main/window-controls'
import { windowControlChannel } from '../../src/shared/window-controls'

const mocks = vi.hoisted(() => ({ handle: vi.fn() }))
vi.mock('electron', () => ({ ipcMain: { handle: mocks.handle } }))
beforeEach(() => mocks.handle.mockReset())

it('only controls the active application window from its own trusted top frame', () => {
  const url = 'file:///fixture/renderer/index.html'
  const mainFrame = { url }
  const contents = { mainFrame }
  let maximized = false
  const window = { webContents: contents, isDestroyed: () => false, isMaximized: () => maximized,
    minimize: vi.fn(), maximize: () => { maximized = true }, unmaximize: () => { maximized = false }, close: vi.fn() }
  registerWindowControls(() => window as unknown as BrowserWindow, url)
  const [channel, request] = mocks.handle.mock.calls[0]
  expect(channel).toBe(windowControlChannel)
  const event = { senderFrame: mainFrame, sender: contents }
  expect(() => request({ ...event, senderFrame: { url } }, 'close')).toThrow()
  expect(() => request({ ...event, sender: {} }, 'minimize')).toThrow()
  expect(() => request(event, 'resize')).toThrow()
  expect(window.close).not.toHaveBeenCalled()
  expect(window.minimize).not.toHaveBeenCalled()
  expect(request(event, 'state')).toBe(false)
  expect(request(event, 'toggleMaximize')).toBe(true)
  expect(request(event, 'toggleMaximize')).toBe(false)
  request(event, 'minimize')
  request(event, 'close')
  expect(window.minimize).toHaveBeenCalledOnce()
  expect(window.close).toHaveBeenCalledOnce()
})
