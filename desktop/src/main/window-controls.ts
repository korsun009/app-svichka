import { ipcMain, type BrowserWindow } from 'electron'
import { windowControlChannel, windowStateChannel } from '../shared/window-controls'
import { isTrustedSender } from './window-security'

export function registerWindowControls(getWindow: () => BrowserWindow | null, entry: string) {
  ipcMain.handle(windowControlChannel, (event, action: unknown) => {
    const window = getWindow()
    if (!window || window.isDestroyed() || event.sender !== window.webContents ||
        !event.senderFrame || event.senderFrame !== window.webContents.mainFrame || !isTrustedSender(event.senderFrame.url, entry)) {
      throw new Error('Untrusted window control request.')
    }
    switch (action) {
      case 'minimize': return window.minimize()
      case 'close': return window.close()
      case 'toggleMaximize':
        if (window.isMaximized()) window.unmaximize()
        else window.maximize()
        return window.isMaximized()
      case 'state': return window.isMaximized()
      default: throw new Error('Unsupported window control.')
    }
  })
}

export function observeWindowState(window: BrowserWindow) {
  const notify = () => window.webContents.send(windowStateChannel, window.isMaximized())
  window.on('maximize', notify)
  window.on('unmaximize', notify)
}
