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
  IPC_UPDATE_DOWNLOAD,
  IPC_UPDATE_GET,
  IPC_UPDATE_INSTALL,
  IPC_UPDATE_OPEN_RELEASE,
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
  updates: Object.freeze({
    get: () => ipcRenderer.invoke(IPC_UPDATE_GET),
    check: () => ipcRenderer.invoke(IPC_UPDATE_CHECK),
    download: () => ipcRenderer.invoke(IPC_UPDATE_DOWNLOAD),
    install: () => ipcRenderer.invoke(IPC_UPDATE_INSTALL),
    openRelease: () => ipcRenderer.invoke(IPC_UPDATE_OPEN_RELEASE)
  })
})

contextBridge.exposeInMainWorld('codexSwitcher', api)
