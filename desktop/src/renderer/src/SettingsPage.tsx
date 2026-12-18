import { useEffect, useId, useState } from 'react'
import { ArrowRightLeft, Database, FolderOpen, MessagesSquare, Monitor, Settings2 } from 'lucide-react'
import { build } from '../../../package.json'
import type { BootstrapData, RuntimeSummary } from '../../shared/contracts'
import type { Translator } from './locales/i18n'
import { AutomationSettings } from './AutomationSettings'
import { TimeZoneSetting } from './TimeZoneSetting'
import { DesktopNoticeSettings } from './DesktopNoticeSettings'
import { ProfileTransfer } from './ProfileTransfer'
import { Dropdown } from './Dropdown'
import { WindowPreferences } from './WindowPreferences'
import { UpdateSettingsRow, type ReleaseControls } from './release-controls'
import { PageHeader, SettingGroup, SettingRow, type Actions } from './ui'

type Props = {
  data: BootstrapData; runtime: RuntimeSummary; t: Translator; actions: Actions
  refresh: () => Promise<BootstrapData | null>
  updateSettings: (values: Partial<BootstrapData['settings']>) => void
  chooseCodexHome: () => Promise<void>
  release: ReleaseControls
}

const { author } = build.extraMetadata

const tabs = [
  { id: 'interface', label: 'preferences.interface', icon: Monitor },
  { id: 'chats', label: 'preferences.chats', icon: MessagesSquare },
  { id: 'automation', label: 'automation.tab', icon: ArrowRightLeft },
  { id: 'storage', label: 'preferences.storage', icon: Database },
  { id: 'notices', label: 'notifications.title', icon: MessagesSquare },
  { id: 'maintenance', label: 'preferences.maintenance', icon: Settings2 }
] as const

export function SettingsPage({ data, runtime, t, actions, refresh, updateSettings, chooseCodexHome, release }: Props) {
  const [tab, setTab] = useState<(typeof tabs)[number]['id']>('interface')
  const settings = data.settings

  return <section className="page-stack">
    <PageHeader title={t('settings.title')} tabs={
      <div className="segmented settings-tabs" role="group" aria-label={t('settings.title')}>
        {tabs.map(({ id, label, icon: Icon }) => <button key={id} aria-pressed={tab === id}
          onClick={() => { actions.reset(); setTab(id) }}><Icon size={15} />{t(label)}</button>)}
      </div>
    } />
    {tab === 'automation' && <AutomationSettings key={data.diagnostics.codexHome} profiles={data.profiles} t={t} actions={actions} />}
    {tab === 'notices' && <DesktopNoticeSettings t={t} seconds={settings.notificationSeconds ?? 20}
      saveSeconds={async seconds => {
        if (await actions.run('setNotificationSeconds', { seconds })) updateSettings({ notificationSeconds: seconds })
      }} />}
    {tab === 'interface' && <>
      <SettingGroup title={t('preferences.appearance')}>
        <SettingRow title={t('settings.language')}>
          <Dropdown label={t('settings.languageAria')} disabled={actions.busy} value={settings.language}
            options={(['ru', 'en', 'zh'] as const).map(value => ({ value, label: t(`languages.${value}`) }))}
            onChange={async language => {
              if (await actions.run('setLanguage', { language })) updateSettings({ language })
            }} />
        </SettingRow>
        <SettingRow title={t('settings.theme')}>
          <Dropdown label={t('settings.themeAria')} disabled={actions.busy} value={settings.theme}
            options={(['system', 'dark', 'light'] as const).map(value => ({ value, label: t(`themes.${value}`) }))}
            onChange={async theme => {
              if (await actions.run('setTheme', { theme })) updateSettings({ theme })
            }} />
        </SettingRow>
        <TimeZoneSetting settings={settings} actions={actions} t={t} updateSettings={updateSettings} />
      </SettingGroup>
      <WindowPreferences settings={settings} updateSettings={updateSettings} actions={actions} t={t} />
      <SettingGroup title={t('settings.about')}>
        <div className="publisher-credit">
          <span className="publisher-mark" aria-hidden="true" />
          <SettingRow title={t('settings.developer')} description={new URL(author.url).hostname}>
            <strong>{author.name}</strong>
          </SettingRow>
        </div>
      </SettingGroup>
    </>}
    {tab === 'chats' && <>
      <SettingGroup title={t('preferences.chatRecovery')}>
        <SettingRow title={t('preferences.realtime')} description={t('preferences.realtimeHelp')}>
          <Toggle label={t('preferences.realtime')} checked={settings.realtimeChats ?? true} disabled={actions.busy} change={async enabled => {
            if (await actions.run('setRealtimeChats', { enabled })) updateSettings({ realtimeChats: enabled })
          }} />
        </SettingRow>
        <SettingRow title={t('settings.continueChats')} description={t('preferences.continueHelp')}>
          <Toggle label={t('settings.continueChats')} checked={settings.continueActiveChats ?? false} disabled={actions.busy} change={async enabled => {
            if (await actions.run('setContinueActiveChats', { enabled })) updateSettings({ continueActiveChats: enabled })
          }} />
        </SettingRow>
      </SettingGroup>
    </>}
    {tab === 'storage' && <>
      <SettingGroup title={t('preferences.retention')}>
        <Retention settings={settings} updateSettings={updateSettings} actions={actions} t={t} />
      </SettingGroup>
      <SettingGroup title={t('preferences.profilesAndFiles')}>
        <SettingRow title="Codex Home" description={data.diagnostics.codexHome ?? t('settings.codexHomeMissing')}>
          <button className="button" disabled={actions.busy || settings.pendingProfileLogin} onClick={() => void chooseCodexHome()}><FolderOpen size={15} />{t('common.change')}</button>
        </SettingRow>
        <ProfileTransfer disabled={actions.busy} notify={actions.notify} profiles={data.profiles} refresh={async () => { await refresh() }} t={t} />
        <SettingRow title={t('settings.profileProtection')} description={t('settings.profileProtectionDescription')}>
          <span className="status-pill status-pill--ready">{t('common.enabled')}</span>
        </SettingRow>
      </SettingGroup>
    </>}
    {tab === 'maintenance' && <>
      <SettingGroup title={t('settings.updates')}><UpdateSettingsRow t={t} disabled={actions.busy} release={release} /></SettingGroup>
      <SettingGroup title={t('preferences.diagnostics')}>
        <SettingRow title={t('settings.fileAuth')} description={t('settings.fileAuthDescription')}>
          <button className="button" disabled={actions.busy || settings.pendingProfileLogin} onClick={() => void actions.run('ensureFileAuth')}>{t('settings.checkFileAuth')}</button>
        </SettingRow>
        <SettingRow title={t('settings.inventory')} description={t('settings.inventoryDescription')}>
          <button className="button" disabled={actions.busy} onClick={() => void actions.run('writeInventory', undefined, t('settings.reportCreated'))}>{t('settings.createReport')}</button>
        </SettingRow>
        <SettingRow title="config.toml" description={t('preferences.configHelp')}>
          <button className="button" disabled={actions.busy} onClick={() => void actions.run('openConfig', undefined, t('remote.configOpened'))}>{t('common.open')}</button>
        </SettingRow>
        <SettingRow title={t('preferences.openCodex')} description={t('preferences.openCodexHelp')}>
          <button className="button" disabled={actions.busy || runtime.state !== 'closed' || settings.pendingProfileLogin} onClick={async () => {
            if (await actions.run('openCodex', undefined, t('remote.started'))) await refresh()
          }}>{t('common.open')}</button>
        </SettingRow>
      </SettingGroup>
    </>}
  </section>
}

function Toggle({ label, checked, disabled, change }: { label: string; checked: boolean; disabled?: boolean; change: (enabled: boolean) => void }) {
  return <label className="switch-control" title={label}>
    <input type="checkbox" role="switch" aria-label={label} checked={checked} disabled={disabled} onChange={event => change(event.target.checked)} />
    <span aria-hidden="true" />
  </label>
}

function Retention({ settings, updateSettings, actions, t }: Pick<Props, 'updateSettings' | 'actions' | 't'> & { settings: BootstrapData['settings'] }) {
  const backupCurrent = settings.backupDays ?? 30
  const logsCurrent = settings.logDays ?? 7
  const manualCurrent = settings.pruneManualBackups ?? false
  const [backup, setBackup] = useState(String(backupCurrent))
  const [logs, setLogs] = useState(String(logsCurrent))
  const [manual, setManual] = useState(manualCurrent)
  const daysLabel = useId()
  const validDays = (value: string) => /^\d{1,3}$/.test(value) && Number(value) <= 365
  const changed = backup !== String(backupCurrent) || logs !== String(logsCurrent) || manual !== manualCurrent

  useEffect(() => {
    setBackup(String(backupCurrent))
    setLogs(String(logsCurrent))
    setManual(manualCurrent)
  }, [backupCurrent, logsCurrent, manualCurrent])

  async function save() {
    if (!validDays(backup) || !validDays(logs)) return
    const values = { backupDays: Number(backup), pruneManualBackups: manual, logDays: Number(logs) }
    if (await actions.run('setRetention', values, t('preferences.retentionSaved'))) updateSettings(values)
  }

  return <form onSubmit={event => { event.preventDefault(); void save() }}>
    <SettingRow title={t('preferences.backupDays')} description={t('preferences.backupDaysHelp')}>
      <div className="number-unit"><input type="number" aria-label={t('preferences.backupDays')} aria-describedby={daysLabel}
        min={0} max={365} step={1} value={backup} autoComplete="off" onChange={event => setBackup(event.target.value)} required />
        <span id={daysLabel}>{t('preferences.days')}</span></div>
    </SettingRow>
    <SettingRow title={t('preferences.pruneManual')} description={t('preferences.pruneManualHelp')}>
      <Toggle label={t('preferences.pruneManual')} checked={manual} disabled={actions.busy || Number(backup) === 0} change={setManual} />
    </SettingRow>
    <SettingRow title={t('preferences.logDays')} description={t('preferences.logDaysHelp')}>
      <div className="number-unit"><input type="number" aria-label={t('preferences.logDays')} min={0} max={365} step={1}
        value={logs} autoComplete="off" onChange={event => setLogs(event.target.value)} required /><span>{t('preferences.days')}</span></div>
    </SettingRow>
    <div className="settings-footer"><button type="submit" className="button button--primary" disabled={actions.busy || !changed || !validDays(backup) || !validDays(logs)}>{t('common.save')}</button></div>
  </form>
}
