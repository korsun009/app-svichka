import { app, BrowserWindow, dialog, nativeImage, nativeTheme } from 'electron'
import { existsSync, mkdirSync } from 'node:fs'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { dirname, join } from 'node:path'
import applicationIcon from '../../build/icon.ico?asset'
import { defaultWindowBehavior, isWindowBehavior, type BridgeResponse, type WindowBehavior } from '../shared/contracts'
import { rendererReadinessArgument } from '../shared/ipc'
import { APP_NAME } from '../shared/branding'
import { autostartArgument, clearAutostartArgument, autostartMatches, clearAutostart, readAutostartEntries, syncAutostart } from './autostart'
import { BackendClient } from './backend-client'
import { registerIpc, unregisterIpc } from './ipc'
import {
  acknowledgeUpdatedLaunch, canStartDesktopDuringUpdate, createReleaseManager,
  isUpdatedTrialLaunch, launchUpdateHelperIfRequested, retryUpdateCleanup
} from './release-service'
import { waitForRendererStartup } from './startup-readiness'
import { desktopNotices } from './desktop-notices'
import { DesktopTray, type DesktopState } from './tray'
import { registerWindowControls, observeWindowState } from './window-controls'
import { createTranslator, resolveLanguage } from '../renderer/src/locales/i18n'
import { createWindowOptions } from './window-security'
import { Workers } from './workers'

const loginSettings = { readEntries: readAutostartEntries, setLoginItemSettings: app.setLoginItemSettings.bind(app) }

if (!launchUpdateHelperIfRequested()) {
  if (app.isPackaged && process.platform === 'win32' && process.argv.includes(clearAutostartArgument)) {
    void app.whenReady().then(async () => {
      await clearAutostart(loginSettings, process.execPath)
      app.quit()
    }).catch(() => app.exit(1))
  } else {
    void runDesktop().catch(error => {
      if (!isUpdatedTrialLaunch()) showStartupError('initialize desktop', error)
      app.exit(1)
    })
  }
}

function startupTranslator() {
  const locale = app.isReady() ? app.getLocale() : Intl.DateTimeFormat().resolvedOptions().locale
  return createTranslator(resolveLanguage(locale))
}

function showStartupError(stage: string, reason: unknown, key: 'window.startupError' | 'window.reopenError' = 'window.startupError'): void {
  if (!app.isPackaged && process.env.CODEX_SWITCHER_E2E === '1') {
    console.error(`[Svichka fixture] ${stage}`, reason)
  }
  dialog.showErrorBox(APP_NAME, startupTranslator()(key))
}

async function runDesktop(): Promise<void> {
  const currentDirectory = dirname(fileURLToPath(import.meta.url))
  const trial = isUpdatedTrialLaunch()
  const isE2E = process.env.CODEX_SWITCHER_E2E === '1'
  const hiddenFixture = !app.isPackaged && isE2E && !!process.env.CODEX_SWITCHER_CORE_ROOT &&
    !!process.env.CODEX_SWITCHER_E2E_UPDATE_URL
  const ownsAutostart = process.platform === 'win32' && app.isPackaged && !isE2E
  // Keep the existing Electron state and singleton identity across the rename.
  const legacyUserData = join(app.getPath('appData'), 'codex-account-switcher-desktop')
  const userData = (isE2E && process.env.CODEX_SWITCHER_E2E_USER_DATA) || legacyUserData
  const hasOlderDesktopState = existsSync(join(userData, 'Preferences'))
  mkdirSync(userData, { recursive: true })
  app.setPath('userData', userData)

  // A manual launch during installation must not reserve the singleton while
  // the updater is starting its verified replacement.
  if (!await canStartDesktopDuringUpdate()) {
    app.exit(0)
    return
  }
  const hasLock = app.requestSingleInstanceLock()
  if (!hasLock) {
    app.quit()
    return
  }

  let mainWindow: BrowserWindow | null = null
  let tray: DesktopTray | undefined
  let notices: ReturnType<typeof desktopNotices> | undefined
  let stopUpdatesListener: (() => void) | undefined
  let desktopState: DesktopState
  let stopPromise: Promise<boolean> | undefined
  let allowQuit = false
  let initialized = false
  let savingSettings = false
  let startupAutostart: Promise<void> | undefined
  let showOnReady = !process.argv.includes(autostartArgument)
  const translate = () => desktopState ? createTranslator(desktopState.language) : startupTranslator()
  const backend = new BackendClient((key, variables) => translate()(key, variables))
  const toolsBackend = new BackendClient((key, variables) => translate()(key, variables))
  const workers = new Workers(backend, isE2E, () => reopen('studio'))
  const updates = createReleaseManager({ bridge: backend, stopForUpdate: () => stopDesktop(true) })
  const developmentUrl = !app.isPackaged ? process.env.ELECTRON_RENDERER_URL : undefined
  const entry = developmentUrl ?? pathToFileURL(join(currentDirectory, '../renderer/index.html')).toString()

  // Electron can destroy the native window before delivering its 'closed' callback.
  function currentMainWindow(): BrowserWindow | null {
    return mainWindow && !mainWindow.isDestroyed() ? mainWindow : null
  }

  async function createMainWindow(confirmStartup = false): Promise<void> {
    if (currentMainWindow() || stopPromise || allowQuit) return
    nativeTheme.themeSource = desktopState.theme
    const preload = join(currentDirectory, '../preload/index.cjs')
    const options = createWindowOptions(preload, nativeTheme.shouldUseDarkColors ? '#0d0f0e' : '#f3f5f2')
    if (confirmStartup && options.webPreferences) options.webPreferences.additionalArguments = [rendererReadinessArgument]
    if (app.isPackaged && !isE2E && options.webPreferences) {
      const flags = options.webPreferences.additionalArguments ?? []
      options.webPreferences.additionalArguments = [
        ...flags, '--svichka-welcome', ...(trial || hasOlderDesktopState ? ['--svichka-upgrade'] : [])
      ]
    }
    if (hiddenFixture && options.webPreferences) options.webPreferences.backgroundThrottling = false
    const window = new BrowserWindow({ ...options, icon: applicationIcon })
    mainWindow = window
    observeWindowState(window)
    window.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
    window.webContents.on('will-navigate', (event, url) => {
      if (url !== entry) event.preventDefault()
    })
    window.once('ready-to-show', () => {
      if (!hiddenFixture && !confirmStartup && window === currentMainWindow() && !stopPromise) window.show()
    })
    window.on('closed', () => {
      if (window !== mainWindow) return
      mainWindow = null
      if (initialized && !stopPromise && !allowQuit && desktopState.windowBehavior.closeAction === 'quit') app.quit()
    })
    if (developmentUrl) await window.loadURL(entry)
    else await window.loadFile(join(currentDirectory, '../renderer/index.html'))
  }

  async function showMainWindow(): Promise<void> {
    if (stopPromise || allowQuit) return
    if (!initialized) {
      showOnReady = true
      return
    }
    const window = currentMainWindow()
    if (!window) {
      await createMainWindow()
      return
    }
    if (hiddenFixture) return
    if (window.isMinimized()) window.restore()
    window.show()
    window.focus()
  }

  async function saveWindowBehavior(value: unknown): Promise<BridgeResponse<WindowBehavior>> {
    if (!isWindowBehavior(value) || savingSettings || !backend.canAdmitRequests) {
      return { id: '', ok: false, data: null, error: null }
    }
    const previous = desktopState.windowBehavior
    savingSettings = true
    try {
      if (ownsAutostart && previous.startAtLogin !== value.startAtLogin) {
        await startupAutostart
        await syncAutostart(loginSettings, process.execPath, value.startAtLogin, true)
        if (!await autostartMatches(loginSettings, process.execPath, value.startAtLogin)) throw new Error()
      }
      const result = await backend.invoke<WindowBehavior>('setWindowBehavior', value)
      if (!result.ok || !result.data) throw new Error()
      desktopState.windowBehavior = result.data
      tray?.update(desktopState)
      return result
    } catch {
      if (ownsAutostart && previous.startAtLogin !== value.startAtLogin) {
        try { await syncAutostart(loginSettings, process.execPath, previous.startAtLogin) } catch { /* Reconciled on next launch. */ }
      }
      return { id: '', ok: false, data: null, error: null }
    } finally {
      savingSettings = false
    }
  }

  function stopDesktop(forUpdate: boolean): Promise<boolean> {
    if (stopPromise) return forUpdate ? Promise.resolve(false) : stopPromise
    if (forUpdate && savingSettings) return Promise.resolve(false)
    stopPromise = drainDesktop(forUpdate).finally(() => { stopPromise = undefined })
    return stopPromise
  }

  async function drainDesktop(forUpdate: boolean): Promise<boolean> {
    toolsBackend.pause()
    backend.pause()
    updates.stopPolling()
    tray?.stop()
    try {
      // Stop optional API admission first. The workers finish already authorized
      // mutations before exiting, and the bridge drains its own switch tickets.
      if (!await workers.stop()) return false
      if (forUpdate) {
        const ready = await backend.prepareShutdown()
        if (!ready.ok || ready.data?.pendingProfileLogin !== false) return false
      }
      if (!await toolsBackend.shutdown()) return false
      if (!await backend.shutdown()) return false
      allowQuit = true
      notices?.stop()
      unregisterIpc()
      stopUpdatesListener?.()
      toolsBackend.dispose()
      backend.dispose()
      tray?.dispose()
      tray = undefined
      if (mainWindow && !mainWindow.isDestroyed()) mainWindow.destroy()
      return true
    } catch {
      return false
    } finally {
      if (!allowQuit) {
        toolsBackend.resume()
        backend.resume()
        workers.start()
        updates.beginPolling()
        tray?.start()
      }
    }
  }

  const reopen = (stage: string) => void showMainWindow().catch(error => showStartupError(stage, error, 'window.reopenError'))
  app.on('second-instance', (_event, args) => {
    if (!args.includes(autostartArgument)) reopen('reopen on second instance')
  })
  app.on('activate', () => { reopen('reopen on activate') })

  app.on('before-quit', (event) => {
    if (allowQuit) return
    event.preventDefault()
    if (stopPromise) return
    void stopDesktop(false).then(stopped => {
      if (stopped) app.quit()
      else dialog.showErrorBox(APP_NAME, createTranslator(desktopState?.language ?? resolveLanguage(app.getLocale()))('window.quitBusy'))
    })
  })
  app.on('window-all-closed', () => {
    if (!stopPromise && !allowQuit && (desktopState?.windowBehavior.closeAction ?? 'quit') === 'quit') app.quit()
  })

  void app.whenReady().then(async () => {
    try {
      if (process.platform === 'win32') app.setAppUserModelId('app.codexaccountswitcher.desktop')
      await workers.migrate()
      if (stopPromise || allowQuit) return
      const response = await backend.invoke<DesktopState>('getDesktopState')
      if (!response.ok || !response.data) throw new Error()
      if (stopPromise || allowQuit) return
      desktopState = { ...response.data, windowBehavior: response.data.windowBehavior ?? defaultWindowBehavior }
      let icon = nativeImage.createFromPath(applicationIcon)
      if (icon.isEmpty()) icon = await app.getFileIcon(process.execPath, { size: 'small' })
      if (stopPromise || allowQuit) return
      tray = new DesktopTray(icon, backend, desktopState, {
        open: () => reopen('reopen from tray'),
        quit: () => app.quit(),
        checkUpdate: () => { void updates.check().catch(() => {}) },
        applyUpdate: () => { void updates.start().catch(() => {}) },
        updateState: () => updates.get(),
        switchFailed: name => notices?.switchFailed(name),
        watchSwitch: async (id, name, key) => { await notices?.watchSwitch(id, name, key) },
        refresh: (state) => { if (!savingSettings) desktopState = state }
      })
      stopUpdatesListener = updates.subscribe(() => tray?.update())
      registerWindowControls(currentMainWindow, entry)
      registerIpc(backend, updates, entry, () => {
        void workers.reconcile()
        void tray?.refresh()
      }, saveWindowBehavior, translate, (id, name) => {
        const profile = desktopState.profiles.find(row => row.name === name)
        const key = desktopState.runtime.state === 'closed' ? 'profiles.opened' : profile?.active ? 'profiles.restarted' : 'profiles.switched'
        void notices?.watchSwitch(id, profile?.displayName ?? name, key)
      }, toolsBackend)
      const currentRenderer = () => currentMainWindow()?.webContents
      notices = desktopNotices(userData,currentRenderer,()=>desktopState.language,backend,updates,showMainWindow,!isE2E,
        () => desktopState.notificationSeconds ?? 20)
      const readiness = trial ? waitForRendererStartup(entry, currentRenderer) : undefined
      try {
        if (trial || showOnReady || !desktopState.windowBehavior.startAtLogin || desktopState.windowBehavior.loginMode !== 'tray') {
          await createMainWindow(trial)
        }
        if (readiness) {
          if (!await readiness.result) throw new Error('The updated renderer did not finish startup.')
          const contents = currentRenderer()
          if (!contents || contents.isDestroyed() || contents.isCrashed()) throw new Error('The updated renderer exited.')
          await acknowledgeUpdatedLaunch()
          if (!stopPromise) BrowserWindow.fromWebContents(contents)?.show()
        } else {
          void retryUpdateCleanup().catch(() => {})
        }
      } finally {
        readiness?.cancel()
      }
      if (ownsAutostart && !savingSettings) {
        startupAutostart = syncAutostart(loginSettings, process.execPath, desktopState.windowBehavior.startAtLogin)
          .catch(() => { /* Registry access can be restricted. */ })
        await startupAutostart
      }
      if (stopPromise || allowQuit) return
      workers.start()
      tray.start()
      initialized = true
      if (!isE2E || process.env.CODEX_SWITCHER_E2E_UPDATE_URL) updates.beginPolling()
    } catch (error) {
      if (!trial) showStartupError('start desktop window', error)
      app.quit()
    }
  })
}
