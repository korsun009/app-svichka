import type { WindowControls } from '../../shared/window-controls'
import type { DesktopApi } from '../../shared/contracts'

declare module '*.css'

declare global {
  interface Window {
    codexSwitcher: DesktopApi
    svichkaWindow: WindowControls
  }
}

export {}
