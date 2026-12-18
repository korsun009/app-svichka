import { app, dialog, ipcMain, nativeTheme, shell, type IpcMainInvokeEvent } from 'electron'
import { isBackendCommand, type BridgeResponse, type DesktopApi, type WindowBehavior } from '../shared/contracts'
import {
  allowedIpcChannels,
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
} from '../shared/ipc'
import { createTranslator, type Translator } from '../renderer/src/locales/i18n'
import { BackendClient } from './backend-client'
import { compatibilityIssuesUrl } from './release-download'
import type { UpdateManager } from './update-manager'
import { isTrustedSender } from './window-security'

function assertTrusted(event: IpcMainInvokeEvent, trustedEntryUrl: string): void {
  if (!event.senderFrame || !isTrustedSender(event.senderFrame.url, trustedEntryUrl)) {
    throw new Error('Untrusted renderer request.')
  }
}

export function registerIpc(backend: BackendClient, updates: UpdateManager, trustedEntryUrl: string, reconcileWorkers: () => void,
  setWindowBehavior?: (value: unknown) => Promise<BridgeResponse<WindowBehavior>>, translator: () => Translator = () => createTranslator('ru'),
  switchStarted?: (operationId: string, name: string) => void, toolsBackend = backend): void {
  let managing = false
  ipcMain.handle(IPC_EXPORT_PROFILES, async (event, names: unknown, password: unknown) => {
    assertTrusted(event, trustedEntryUrl)
    validateTransferPassword(password)
    if (!Array.isArray(names) || names.length < 1 || names.length > 1000 ||
        names.some(n => typeof n !== 'string' || n.length < 1 || n.length > 200 || /[\u0000-\u001f\u007f\\/]/.test(n)) || new Set(names).size !== names.length)
      throw new Error('transfer.invalidSelection')
    const result = await dialog.showSaveDialog({ defaultPath: 'Svichka.codexprofiles', filters: [{ name: translator()('window.profilesFile'), extensions: ['codexprofiles'] }], properties: ['dontAddToRecent'] })
    if (result.canceled || !result.filePath) return { canceled: true }
    const response = await backend.invoke<{count: number}>('exportProfiles', { names, password, path: result.filePath })
    return response.ok ? { canceled: false, count: response.data?.count } : { canceled: false, error: response.error }
  })
  ipcMain.handle(IPC_IMPORT_PROFILES, async (event, password: unknown) => {
    assertTrusted(event, trustedEntryUrl)
    validateTransferPassword(password)
    const result = await dialog.showOpenDialog({ filters: [{ name: translator()('window.profilesFile'), extensions: ['codexprofiles'] }], properties: ['openFile', 'dontAddToRecent'] })
    if (result.canceled || !result.filePaths[0]) return { canceled: true }
    const response = await backend.invoke<{count: number}>('importProfiles', { password, path: result.filePaths[0] })
    return response.ok ? { canceled: false, count: response.data?.count } : { canceled: false, error: response.error }
  })
  ipcMain.handle(IPC_INVOKE, async (event, command: unknown, payload?: unknown) => {
    assertTrusted(event, trustedEntryUrl)
    if (!isBackendCommand(command)) {
      throw new Error('Unsupported desktop command.')
    }
    if (command === 'runStudio') return toolsBackend.invoke(command, payload)
    if (command === 'manageIntegration') {
      const failure = (error:string) => ({id:'integration',ok:false,data:null,error})
      if (managing || !app.isPackaged || process.env.CODEX_SWITCHER_E2E === '1') return failure('studio.integrationUnavailable')
      const {target,action,configure,chat} = (payload ?? {}) as Record<string,unknown>
      if ((target !== 'pi' && target !== 'paseo') || (action !== 'install' && action !== 'remove') ||
          typeof configure !== 'boolean' || typeof chat !== 'boolean') return failure('studio.invalid')
      managing = true
      try {
        const {installIntegration} = await import('./install-integrations')
        if (action === 'install') {
          const status = await backend.invoke<{ enabled:boolean }>('getApiStatus')
          if (!status.data?.enabled) return failure('studio.apiDisabled')
          await installIntegration(target,action)
        }
        const result = await backend.invoke('provisionIntegration',{target,action,configure,chat})
        if (result.ok && action === 'remove') await installIntegration(target,action)
        return result
      } catch (e) {
        return failure(e instanceof Error && /^studio\.integration[A-Za-z]+$/.test(e.message) ? e.message : 'studio.integrationFailed')
      } finally { managing = false }
    }
    if (command === 'setWindowBehavior' && setWindowBehavior) return setWindowBehavior(payload)
    const response = await backend.invoke(command, payload)
    if (response.ok && command === 'startProfileSwitch' && payload && typeof payload === 'object' &&
        'name' in payload && typeof payload.name === 'string') {
      const result = response.data
      if (result && typeof result === 'object' && 'operationId' in result && typeof result.operationId === 'string') {
        switchStarted?.(result.operationId, payload.name)
      }
    }
    if (response.ok && (command === 'createApiKey' || command === 'deleteApiKey' || command === 'configureApi' ||
        command === 'createRemoteConnection' || command === 'deleteRemoteConnection' || command === 'setRealtimeChats' ||
        command === 'setLanguage' || command === 'setNotificationSeconds' || command === 'startProfileSwitch')) reconcileWorkers()
    if (command === 'setTheme' && response.ok && payload && typeof payload === 'object' && 'theme' in payload) {
      const theme = (payload as { theme?: unknown }).theme
      if (theme === 'system' || theme === 'dark' || theme === 'light') {
        nativeTheme.themeSource = theme
      }
    }
    return response
  })

  ipcMain.handle(IPC_OPEN_COMPATIBILITY, async (event) => {
    assertTrusted(event, trustedEntryUrl)
    await shell.openExternal(compatibilityIssuesUrl)
  })

  ipcMain.handle(IPC_SAVE_LOGS, async (event) => {
    assertTrusted(event, trustedEntryUrl)
    const destination = await dialog.showSaveDialog({
      defaultPath: 'svichka-log.jsonl',
      filters: [{ name: translator()('window.logFile'), extensions: ['jsonl'] }],
      properties: ['dontAddToRecent']
    })
    if (destination.canceled || !destination.filePath) return { canceled: true }
    try {
      const response = await backend.invoke('exportLogs', { path: destination.filePath })
      if (!response.ok) return { canceled: false, error: 'logs.exportError' }
      return { canceled: false }
    } catch {
      return { canceled: false, error: 'logs.exportError' }
    }
  })

  ipcMain.handle(IPC_SELECT_CODEX_HOME, async (event, requestedTitle?: unknown) => {
    assertTrusted(event, trustedEntryUrl)
    const title = typeof requestedTitle === 'string' && requestedTitle.length <= 120 && !/[\u0000-\u001f\u007f]/.test(requestedTitle)
      ? requestedTitle
      : translator()('firstRun.chooseFolder')
    const result = await dialog.showOpenDialog({
      title,
      properties: ['openDirectory', 'dontAddToRecent']
    })
    return result.canceled ? null : (result.filePaths[0] ?? null)
  })

  ipcMain.handle(IPC_UPDATE_GET, (event) => {
    assertTrusted(event, trustedEntryUrl)
    return updates.get()
  })

  ipcMain.handle(IPC_UPDATE_CHECK, async (event) => {
    assertTrusted(event, trustedEntryUrl)
    return await updates.check()
  })

  ipcMain.handle(IPC_UPDATE_START, async (event) => {
    assertTrusted(event, trustedEntryUrl)
    return await updates.start()
  })

  ipcMain.handle(IPC_UPDATE_DISMISS, async (event, version: unknown) => {
    assertTrusted(event, trustedEntryUrl)
    return await updates.dismiss(version)
  })
}

export function unregisterIpc(): void {
  for (const channel of allowedIpcChannels) {
    ipcMain.removeHandler(channel)
  }
}

export type { DesktopApi }
export {
  allowedIpcChannels,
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
}

function validateTransferPassword(value: unknown): asserts value is string {
  if (typeof value !== 'string' || value.length < 12 || value.length > 1024) throw new Error('transfer.passwordInvalid')
}
