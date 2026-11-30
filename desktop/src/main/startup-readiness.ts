import { ipcMain, type IpcMainInvokeEvent, type WebContents } from 'electron'
import { IPC_RENDERER_READY } from '../shared/ipc'
import { isTrustedSender } from './window-security'

export function matchesStartupRenderer(event: Pick<IpcMainInvokeEvent, 'sender' | 'senderFrame'>,
  expected: WebContents | undefined, entry: string): boolean {
  const frame = event.senderFrame
  if (!expected || expected.isDestroyed() || expected.isCrashed() || event.sender !== expected || !frame) return false
  return frame.processId === expected.mainFrame.processId && frame.routingId === expected.mainFrame.routingId &&
    isTrustedSender(frame.url, entry)
}

export function waitForRendererStartup(entry: string, contents: () => WebContents | undefined, timeout = 30_000) {
  let finish!: (accepted: boolean) => void
  const result = new Promise<boolean>(resolve => { finish = resolve })
  let complete = false
  const settle = (accepted: boolean) => {
    if (complete) return
    complete = true
    clearTimeout(timer)
    ipcMain.removeHandler(IPC_RENDERER_READY)
    finish(accepted)
  }
  const timer = setTimeout(() => settle(false), timeout)
  ipcMain.handle(IPC_RENDERER_READY, event => {
    if (!matchesStartupRenderer(event, contents(), entry)) return
    settle(true)
  })
  return { result, cancel: () => settle(false) }
}
