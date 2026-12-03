import { windowControlChannel, windowStateChannel, type WindowControls, type WindowAction } from '../shared/window-controls'
import { contextBridge, ipcRenderer } from 'electron'
import type { BackendCommand, BridgeResponse, DesktopApi } from '../shared/contracts'
import {
  IPC_SAVE_LOGS,
  IPC_OPEN_COMPATIBILITY,
  IPC_EXPORT_PROFILES,
  IPC_IMPORT_PROFILES,
  IPC_INVOKE,
  IPC_SELECT_CODEX_HOME,
  IPC_UPDATE_CHECK,
  IPC_UPDATE_START,
  IPC_UPDATE_GET,
  IPC_UPDATE_DISMISS,
  IPC_RENDERER_READY,
  rendererReadinessArgument,
} from '../shared/ipc'

const api: DesktopApi = Object.freeze({
  invoke: <T>(command: BackendCommand, payload?: unknown): Promise<BridgeResponse<T>> =>
    ipcRenderer.invoke(IPC_INVOKE, command, payload) as Promise<BridgeResponse<T>>,
  exportProfiles: (names: string[], password: string) => ipcRenderer.invoke(IPC_EXPORT_PROFILES, names, password),
  importProfiles: (password: string) => ipcRenderer.invoke(IPC_IMPORT_PROFILES, password),
  selectCodexHome: (title?: string) => ipcRenderer.invoke(IPC_SELECT_CODEX_HOME, title),
  saveLogs: () => ipcRenderer.invoke(IPC_SAVE_LOGS),
  openCompatibilityIssues: () => ipcRenderer.invoke(IPC_OPEN_COMPATIBILITY),
  ...(process.argv.includes(rendererReadinessArgument)
    ? { confirmStartup: () => ipcRenderer.invoke(IPC_RENDERER_READY) }
    : {}),
  welcomeEnabled: process.argv.includes('--svichka-welcome'),
  welcomeUpgrade: process.argv.includes('--svichka-upgrade'),
  desktopNotices: {
    get: () => ipcRenderer.invoke('notices:get'),
    set: (kind: import('../shared/desktop-notices').NoticeKind, enabled: boolean) => ipcRenderer.invoke('notices:set',kind,enabled),
    onOpenReset: (callback:(id:string)=>void) => {
      const receive = async () => {
        const id: unknown = await ipcRenderer.invoke('notices:take-reset')
        if (typeof id === 'string') callback(id)
      }
      const notify = () => { void receive().catch(() => {}) }
      ipcRenderer.on('notices:open-reset', notify)
      notify() // Collect a click made while the window or React subscription was starting.
      return () => { ipcRenderer.off('notices:open-reset', notify) }
    }
  },
  updates: Object.freeze({
    get: () => ipcRenderer.invoke(IPC_UPDATE_GET),
    check: () => ipcRenderer.invoke(IPC_UPDATE_CHECK),
    start: () => ipcRenderer.invoke(IPC_UPDATE_START),
    dismiss: (version: string) => ipcRenderer.invoke(IPC_UPDATE_DISMISS, version),
  })
})

const control = (action: WindowAction) => ipcRenderer.invoke(windowControlChannel, action)
const windowControls: WindowControls = {
  minimize: () => control('minimize'),
  toggleMaximize: () => control('toggleMaximize'),
  close: () => control('close'),
  isMaximized: () => control('state'),
  onMaximized: change => {
    const listener = (_event: unknown, value: unknown) => { if (typeof value === 'boolean') change(value) }
    ipcRenderer.on(windowStateChannel, listener)
    return () => { ipcRenderer.removeListener(windowStateChannel, listener) }
  }
}

contextBridge.exposeInMainWorld('svichkaWindow', Object.freeze(windowControls))
contextBridge.exposeInMainWorld('codexSwitcher', api)
