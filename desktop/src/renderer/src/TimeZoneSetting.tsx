import { useMemo } from 'react'
import type { BootstrapData } from '../../shared/contracts'
import { Dropdown } from './Dropdown'
import type { Translator } from './locales/i18n'
import { timeZones } from './time-zone'
import { SettingRow, type Actions } from './ui'

export function TimeZoneSetting({ settings, actions, t, updateSettings }: {
  settings: BootstrapData['settings']; actions: Actions; t: Translator
  updateSettings: (value: Partial<BootstrapData['settings']>) => void
}) {
  const options = useMemo(() => timeZones().map(value => ({
    value, label: value === 'system' ? t('resets.systemZone') : value.replaceAll('_', ' ')
  })), [t])
  return <SettingRow title={t('resets.timeZone')}>
    <Dropdown value={settings.timeZone ?? 'system'} options={options} disabled={actions.busy}
      label={t('resets.timeZone')} onChange={async timeZone => {
        if (await actions.run('setTimeZone', { timeZone })) updateSettings({ timeZone })
      }} />
  </SettingRow>
}

