import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { IpcMainInvokeEvent, WebContents } from 'electron'
import { waitForRendererStartup } from '../../src/main/startup-readiness'

const api = vi.hoisted(() => ({ handle: vi.fn(), removeHandler: vi.fn() }))
vi.mock('electron', () => ({ ipcMain: api }))

const entry = 'file:///C:/Switcher/renderer/index.html'
const mainFrame = { processId: 7, routingId: 12, url: entry }
const live = { isDestroyed: () => false, isCrashed: () => false, mainFrame } as unknown as WebContents

beforeEach(() => { vi.useFakeTimers(); vi.clearAllMocks() })
afterEach(() => { vi.useRealTimers() })

it('waits for the exact live main renderer to finish startup', async () => {
  const readiness = waitForRendererStartup(entry, () => live, 500)
  const handler: (event: Partial<IpcMainInvokeEvent>) => void = api.handle.mock.calls[0][1]
  const bound = vi.fn()
  void readiness.result.then(bound)
  handler({ sender: {} as WebContents, senderFrame: mainFrame as IpcMainInvokeEvent['senderFrame'] })
  handler({ sender: live, senderFrame: { ...mainFrame, routingId: 14 } as IpcMainInvokeEvent['senderFrame'] })
  handler({ sender: live, senderFrame: { ...mainFrame, url: 'file:///C:/Switcher/secondary.html' } as IpcMainInvokeEvent['senderFrame'] })
  await vi.advanceTimersByTimeAsync(100)
  expect(bound).not.toHaveBeenCalled()
  handler({ sender: live, senderFrame: mainFrame as IpcMainInvokeEvent['senderFrame'] })
  await expect(readiness.result).resolves.toBe(true)
  expect(api.removeHandler).toHaveBeenCalledOnce()
  readiness.cancel()
  expect(api.removeHandler).toHaveBeenCalledOnce()
})

it('clears the handler on timeout without accepting a failed startup', async () => {
  const readiness = waitForRendererStartup(entry, () => undefined, 500)
  await vi.advanceTimersByTimeAsync(500)
  await expect(readiness.result).resolves.toBe(false)
  expect(api.removeHandler).toHaveBeenCalledOnce()
})
