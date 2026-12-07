import type { BootstrapData, WindowBehavior } from '../../shared/contracts'
import { defaultWindowBehavior } from '../../shared/contracts'
import type { Translator } from './locales/i18n'
import { Dropdown } from './Dropdown'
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
      <Dropdown label={t('preferences.loginWindow')} disabled={!behavior.startAtLogin || actions.busy} value={behavior.loginMode}
        options={[{ value: 'window', label: t('preferences.openWindow') }, { value: 'tray', label: t('preferences.trayOnly') }]} onChange={loginMode => void update({ loginMode })} />
    </SettingRow>
    <SettingRow title={t('preferences.windowClosed')}>
      <Dropdown label={t('preferences.windowClosed')} disabled={actions.busy} value={behavior.closeAction}
        options={[{ value: 'quit', label: t('preferences.trayQuit') }, { value: 'tray', label: t('preferences.minimizeToTray') }]} onChange={closeAction => void update({ closeAction })} />
    </SettingRow>
  </SettingGroup>
}
