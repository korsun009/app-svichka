import { useEffect, useId, useState } from 'react'
import { Database, FolderOpen, MessagesSquare, Monitor, Settings2 } from 'lucide-react'
import { build } from '../../../package.json'
import type { BootstrapData, RuntimeSummary, UpdateState } from '../../shared/contracts'
import { formatDateTime, type Translator } from './locales/i18n'
import { ProfileTransfer } from './ProfileTransfer'
import { PageHeader, SettingGroup, SettingRow, useBridgeQuery, type Actions } from './ui'

type Props = {
  data: BootstrapData; runtime: RuntimeSummary; t: Translator; actions: Actions
  refresh: () => Promise<BootstrapData | null>
  updateSettings: (values: Partial<BootstrapData['settings']>) => void
  chooseCodexHome: () => Promise<void>
}

const { author } = build.extraMetadata

const tabs = [
  { id: 'interface', label: 'preferences.interface', icon: Monitor },
  { id: 'chats', label: 'preferences.chats', icon: MessagesSquare },
  { id: 'storage', label: 'preferences.storage', icon: Database },
  { id: 'maintenance', label: 'preferences.maintenance', icon: Settings2 }
] as const

export function SettingsPage({ data, runtime, t, actions, refresh, updateSettings, chooseCodexHome }: Props) {
  const [tab, setTab] = useState<(typeof tabs)[number]['id']>('interface')
  const settings = data.settings

  return <section className="page-stack">
    <PageHeader title={t('settings.title')} />
    <div className="segmented settings-tabs" role="group" aria-label={t('settings.title')}>
      {tabs.map(({ id, label, icon: Icon }) => <button key={id} aria-pressed={tab === id}
        onClick={() => { actions.reset(); setTab(id) }}><Icon size={15} />{t(label)}</button>)}
    </div>
    {tab === 'interface' && <>
      <SettingGroup title={t('preferences.appearance')}>
        <SettingRow title={t('settings.language')}>
          <select aria-label={t('settings.languageAria')} disabled={actions.busy} value={settings.language} onChange={async event => {
            const language = event.target.value as BootstrapData['settings']['language']
            if (await actions.run('setLanguage', { language })) updateSettings({ language })
          }}><option value="ru">{t('languages.ru')}</option><option value="en">{t('languages.en')}</option><option value="zh">{t('languages.zh')}</option></select>
        </SettingRow>
        <SettingRow title={t('settings.theme')}>
          <select aria-label={t('settings.themeAria')} disabled={actions.busy} value={settings.theme} onChange={async event => {
            const theme = event.target.value as BootstrapData['settings']['theme']
            if (await actions.run('setTheme', { theme })) updateSettings({ theme })
          }}><option value="system">{t('themes.system')}</option><option value="dark">{t('themes.dark')}</option><option value="light">{t('themes.light')}</option></select>
        </SettingRow>
      </SettingGroup>
      <SettingGroup title={t('settings.about')}>
        <SettingRow title={t('settings.developer')} description={new URL(author.url).hostname}>
          <strong>{author.name}</strong>
        </SettingRow>
      </SettingGroup>
    </>}
    {tab === 'chats' && <>
      <ChatSnapshotRefresh updateSettings={updateSettings} />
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
      {settings.chatSnapshot && <details className="panel disclosure">
        <summary>{t('settings.savedChatStates')} · {formatDateTime(settings.chatSnapshot.capturedAt, settings.language)}</summary>
        <div className="disclosure-body">
          <p>{t('settings.savedChatStatesDescription')}</p>
          {settings.chatSnapshot.chats.length === 0 && <p>{t('settings.noSavedChatStates')}</p>}
          {settings.chatSnapshot.chats.map(chat => <div className="chat-state-row" key={chat.id}><div className="row-copy">
            <strong>{chat.title}</strong>
            <span>{chat.error || chat.turnStatus === 'failed' ? t('settings.chatFailed') : chat.activeFlags?.length ? t('settings.chatWaiting') : chat.status === 'active' ? t('settings.chatActive') : t('settings.chatSaved')}{chat.unread && ' · ' + t('settings.chatUnread')}</span>
            {chat.continuation && <span>{t(chat.continuation === 'sent' ? 'settings.chatResumed'
              : chat.continuation === 'alreadyStarted' ? 'settings.chatAlreadyStarted'
              : chat.continuation === 'skipped' ? 'settings.chatSkipped'
              : chat.continuation === 'unavailable' ? 'settings.chatUnavailable' : 'settings.chatUncertain')}</span>}
            {chat.error && <details><summary>{t('settings.chatError')}</summary><pre className="chat-error-detail">{chat.error}</pre></details>}
          </div></div>)}
        </div>
      </details>}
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
      <SettingGroup title={t('settings.updates')}><UpdatesRow t={t} disabled={actions.busy} /></SettingGroup>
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

function ChatSnapshotRefresh({ updateSettings }: Pick<Props, 'updateSettings'>) {
  const { data } = useBridgeQuery<BootstrapData['settings']>('getSettings', 5_000)
  useEffect(() => {
    if (data && Object.hasOwn(data, 'chatSnapshot')) updateSettings({ chatSnapshot: data.chatSnapshot })
  }, [data, updateSettings])
  return null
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

function UpdatesRow({ t, disabled }: { t: Translator; disabled: boolean }) {
  const [state, setState] = useState<UpdateState | null>(null)
  const [working, setWorking] = useState(false)
  const [failed, setFailed] = useState(false)

  useEffect(() => {
    let alive = true
    void window.codexSwitcher.updates.get().then(next => { if (alive) setState(next) }).catch(() => { if (alive) setFailed(true) })
    return () => { alive = false }
  }, [])

  const inProgress = state?.phase === 'checking' || state?.phase === 'downloading'
  useEffect(() => {
    if (!inProgress) return
    let alive = true
    let checking = false
    const timer = window.setInterval(async () => {
      if (checking) return
      checking = true
      try {
        const next = await window.codexSwitcher.updates.get()
        if (alive) { setState(next); setFailed(false) }
      } catch {
        if (alive) setFailed(true)
      } finally {
        checking = false
      }
    }, 900)
    return () => { alive = false; window.clearInterval(timer) }
  }, [inProgress])

  async function update(action: 'check' | 'download' | 'install' | 'openRelease') {
    setWorking(true)
    setFailed(false)
    if (action === 'check' || action === 'download') {
      setState(current => current ? { ...current, phase: action === 'check' ? 'checking' : 'downloading', downloadPercent: 0 } : current)
    }
    try {
      const next = await window.codexSwitcher.updates[action]()
      if (next) setState(next)
    } catch {
      setFailed(true)
      setState(current => current ? { ...current, phase: 'error', downloadPercent: null } : current)
    } finally {
      setWorking(false)
    }
  }

  function describe() {
    if (failed || state?.phase === 'error') return t('settings.updateError')
    if (!state) return t('common.loadingBackend')
    switch (state.phase) {
      case 'disabled': return t('settings.updateDisabled')
      case 'checking': return t('settings.updateChecking')
      case 'available': return t('settings.updateAvailable', { version: state.availableVersion ?? '' })
      case 'downloading': return t('settings.updateDownloading', { percent: Math.round(state.downloadPercent ?? 0) })
      case 'downloaded': return t('settings.updateDownloaded', { version: state.availableVersion ?? '' })
      case 'up-to-date': return t('settings.updateCurrent', { version: state.currentVersion })
      default: return t('settings.updateIdle', { version: state.currentVersion })
    }
  }

  return <SettingRow title="Codex Account Switcher" description={describe()}>
    <button className="button" disabled={disabled || !state?.supported || working || state.phase === 'checking' || state.phase === 'downloading'} onClick={() => void update('check')}>{t('settings.checkUpdates')}</button>
    {state?.phase === 'available' && <button className="button button--primary" disabled={disabled || working} onClick={() => void update('download')}>{t('settings.downloadUpdate')}</button>}
    {state?.phase === 'downloaded' && <button className="button button--primary" disabled={disabled || working} onClick={() => void update('install')}>{t('settings.installUpdate')}</button>}
    {(state?.phase === 'available' || state?.phase === 'error') && <button className="button" disabled={working} onClick={() => void update('openRelease')}>{t('settings.openRelease')}</button>}
  </SettingRow>
}
