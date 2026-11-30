import { dialog, Menu, Tray, type MenuItemConstructorOptions, type NativeImage } from 'electron'
import type { BootstrapData, ProfileSummary, RuntimeSummary, SwitchStatus, UpdateState, WindowBehavior } from '../shared/contracts'
import { createTranslator, type Translator } from '../renderer/src/locales/i18n'
import type { BackendClient } from './backend-client'

export interface DesktopState {
  language: BootstrapData['settings']['language']
  theme: BootstrapData['settings']['theme']
  windowBehavior: WindowBehavior
  runtime: RuntimeSummary
  profiles: ProfileSummary[]
  pendingProfileLogin: boolean
}

interface TrayActions {
  open: () => void
  quit: () => void
  checkUpdate: () => void
  applyUpdate: () => void
  updateState: () => UpdateState
  refresh: (state: DesktopState) => void
}

function menuLabel(label: string): string {
  return label.replaceAll('&', '&&').replace(/[\u0000-\u001f\u007f]/g, ' ')
}

export function canSwitchFromTray(state: DesktopState, profile: ProfileSummary): boolean {
  return !state.pendingProfileLogin && state.runtime.state !== 'updating' &&
    profile.credentialStatus === 'ready' && (!profile.active || state.runtime.state === 'closed')
}

export function trayMenu(state: DesktopState, update: UpdateState, busy: boolean,
  t: Translator, actions: TrayActions, choose: (profile: ProfileSummary) => void): MenuItemConstructorOptions[] {
  const active = state.profiles.find(profile => profile.active)
  const status = t(state.runtime.state === 'running' ? 'runtime.running'
    : state.runtime.state === 'updating' ? 'runtime.updating' : 'runtime.closed')
  const profiles = state.profiles.map(profile => ({
    label: menuLabel(profile.displayName),
    type: 'checkbox' as const,
    checked: profile.active,
    enabled: !busy && canSwitchFromTray(state, profile),
    click: () => choose(profile)
  }))
  return [
    { label: t('preferences.trayOpen'), click: actions.open },
    { label: menuLabel(status + ' · ' + (active?.displayName ?? t('sidebar.noProfile'))), enabled: false },
    { type: 'separator' },
    { label: t('accounts.switch'), enabled: profiles.some(profile => profile.enabled), submenu: profiles },
    {
      label: update.phase === 'available'
        ? t('preferences.trayUpdate', { version: update.availableVersion ?? '' })
        : t('settings.checkUpdates'),
      enabled: !busy && update.supported && update.phase !== 'checking' && update.phase !== 'handing-off',
      click: update.phase === 'available' ? actions.applyUpdate : actions.checkUpdate
    },
    { type: 'separator' },
    { label: t('preferences.trayQuit'), click: actions.quit }
  ]
}

export class DesktopTray {
  private readonly tray: Tray
  private timer: NodeJS.Timeout | undefined
  private signature = ''
  private refreshing = false
  private switching = false
  private stopped = true

  constructor(icon: NativeImage, private readonly backend: BackendClient,
    private state: DesktopState, private readonly actions: TrayActions) {
    this.tray = new Tray(icon)
    this.tray.on('click', actions.open)
  }

  start(): void {
    if (!this.stopped) return
    this.stopped = false
    this.timer = setInterval(() => void this.refresh(), 10_000)
    this.render()
  }

  stop(): void {
    this.stopped = true
    clearInterval(this.timer)
    this.signature = ''
    this.tray.setContextMenu(null)
  }

  dispose(): void {
    this.stop()
    this.tray.destroy()
  }

  update(state?: DesktopState): void {
    if (state) this.state = state
    this.render()
  }

  async refresh(): Promise<void> {
    if (this.refreshing || this.stopped) return
    this.refreshing = true
    try {
      const response = await this.backend.invoke<DesktopState>('getDesktopState')
      if (!this.stopped && response.ok && response.data) {
        this.state = response.data
        this.actions.refresh(response.data)
        this.render()
      }
    } catch {
      // Keep the previous state until the next read.
    } finally {
      this.refreshing = false
    }
  }

  private render(): void {
    if (this.stopped) return
    const update = this.actions.updateState()
    const t = createTranslator(this.state.language)
    const signature = JSON.stringify([
      this.state.language, this.state.runtime.state, this.state.profiles, this.state.pendingProfileLogin,
      update.phase, update.availableVersion, update.supported, this.switching
    ])
    if (signature === this.signature) return
    this.signature = signature
    this.tray.setToolTip('Codex Account Switcher')
    this.tray.setContextMenu(Menu.buildFromTemplate(
      trayMenu(this.state, update, this.switching, t, this.actions, profile => void this.switchProfile(profile))
    ))
  }

  private async switchProfile(profile: ProfileSummary): Promise<void> {
    if (this.stopped || this.switching || !this.backend.canAdmitRequests) return
    this.switching = true
    this.render()
    const t = createTranslator(this.state.language)
    try {
      const response = await this.backend.invoke<DesktopState>('getDesktopState')
      const state = response.data
      const latest = state?.profiles.find(candidate => candidate.name === profile.name)
      if (!latest || !state || !canSwitchFromTray(state, latest) || this.stopped) return
      const choice = await dialog.showMessageBox({
        type: 'question',
        title: 'Codex Account Switcher',
        message: t('preferences.traySwitchConfirm', { name: latest.displayName }),
        buttons: [t('common.cancel'), t('accounts.switch')],
        defaultId: 0,
        cancelId: 0,
        noLink: true
      })
      if (choice.response !== 1 || this.stopped || !this.backend.canAdmitRequests) return
      // Read again after the dialog in case the pending login or selected profile changed.
      const check = await this.backend.invoke<DesktopState>('getDesktopState')
      const current = check.data?.profiles.find(candidate => candidate.name === latest.name)
      if (!current || !check.data || !canSwitchFromTray(check.data, current) || this.stopped) return
      const result = await this.backend.invoke<{ operationId: string }>('startProfileSwitch', { name: latest.name })
      if (!result.ok || !result.data?.operationId) throw new Error()
      const operationId = result.data.operationId
      // A request to quit can still use the C# operation ticket to wait for a safe point.
      while (!this.stopped) {
        const result = await this.backend.invoke<SwitchStatus>('getSwitchStatus', { operationId })
        if (!result.ok || !result.data) throw new Error()
        const phase = result.data.phase
        if (phase === 'failed') throw new Error()
        if (phase === 'complete' || phase === 'incomplete' || phase === 'replaced') {
          if (!this.stopped) this.tray.displayBalloon({
            title: 'Codex Account Switcher',
            content: phase === 'complete' ? t('profiles.switched', { name: latest.displayName })
              : phase === 'replaced' ? t('notifications.replaced', { name: latest.displayName })
                : t('profiles.continuationIncomplete')
          })
          break
        }
        await new Promise(resolve => setTimeout(resolve, 700))
      }
    } catch {
      if (!this.stopped) this.tray.displayBalloon({
        title: 'Codex Account Switcher', content: t('notifications.failed', { name: profile.displayName })
      })
    } finally {
      this.switching = false
      await this.refresh()
      this.render()
    }
  }
}
