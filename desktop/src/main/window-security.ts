import type { BrowserWindowConstructorOptions } from 'electron'
import { APP_NAME } from '../shared/branding'

export function createWindowOptions(preloadPath: string, backgroundColor = '#0d0f0e'): BrowserWindowConstructorOptions {
  return {
    width: 900,
    height: 560,
    minWidth: 730,
    minHeight: 480,
    show: false,
    frame: false,
    autoHideMenuBar: true,
    backgroundColor,
    title: APP_NAME,
    webPreferences: {
      preload: preloadPath,
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      webSecurity: true,
      allowRunningInsecureContent: false,
      spellcheck: false
    }
  }
}

export function isTrustedSender(senderUrl: string, trustedEntryUrl: string): boolean {
  try {
    const sender = new URL(senderUrl)
    const trusted = new URL(trustedEntryUrl)
    return sender.protocol === trusted.protocol &&
      sender.host === trusted.host &&
      sender.pathname === trusted.pathname &&
      sender.search === trusted.search
  } catch {
    return false
  }
}
