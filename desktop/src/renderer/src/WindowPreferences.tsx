import type { BootstrapData, WindowBehavior } from '../../shared/contracts'
import { defaultWindowBehavior } from '../../shared/contracts'
import type { Translator } from './locales/i18n'
import { SettingGroup, SettingRow, type Actions } from './ui'

interface Props {
  settings: BootstrapData['settings']
  updateSettings: (values: Partial<BootstrapData['settings']>) => void
  actions: Actions
  t: Translator
}

export function WindowPreferences({ settings, updateSettings, actions, t }: Props) {
  const behavior = settings.windowBehavior ?? defaultWindowBehavior
  async function update(changes: Partial<WindowBehavior>) {
    const next = { ...behavior, ...changes }
    if (await actions.run('setWindowBehavior', next)) updateSettings({ windowBehavior: next })
  }

  return <SettingGroup title={t('preferences.windowsBehavior')}>
    <SettingRow title={t('preferences.startAtLogin')}>
      <label className="switch-control">
        <input type="checkbox" role="switch" aria-label={t('preferences.startAtLogin')} checked={behavior.startAtLogin}
          disabled={actions.busy} onChange={event => void update({ startAtLogin: event.target.checked })} />
        <span aria-hidden="true" />
      </label>
    </SettingRow>
    <SettingRow title={t('preferences.loginWindow')}>
      <select aria-label={t('preferences.loginWindow')} disabled={!behavior.startAtLogin || actions.busy}
        value={behavior.loginMode} onChange={event => void update({ loginMode: event.target.value === 'tray' ? 'tray' : 'window' })}>
        <option value="window">{t('preferences.openWindow')}</option>
        <option value="tray">{t('preferences.trayOnly')}</option>
      </select>
    </SettingRow>
    <SettingRow title={t('preferences.windowClosed')}>
      <select aria-label={t('preferences.windowClosed')} disabled={actions.busy}
        value={behavior.closeAction} onChange={event => void update({ closeAction: event.target.value === 'tray' ? 'tray' : 'quit' })}>
        <option value="quit">{t('preferences.trayQuit')}</option>
        <option value="tray">{t('preferences.minimizeToTray')}</option>
      </select>
    </SettingRow>
  </SettingGroup>
}
