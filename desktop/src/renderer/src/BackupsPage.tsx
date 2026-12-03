import { useState } from 'react'
import { Archive, FileDown, Plus, RefreshCw, ScrollText, Trash2 } from 'lucide-react'
import type { ActivityLogEntry, BackupSummary, BootstrapData } from '../../shared/contracts'
import { formatDateTime, type Language, type TranslationKey, type Translator } from './locales/i18n'
import { Confirm, ErrorMessage, HelpPopover, PageHeader, Pending, useBridgeQuery, type Actions } from './ui'

const logEvents: Record<string, TranslationKey> = {
  'profile.switch': 'activity.profileSwitch',
  'profile.login.begin': 'activity.loginBegin',
  'profile.login.finish': 'activity.loginFinish',
  'profile.login.cancel': 'activity.loginCancel',
  'profile.update': 'activity.profileUpdate',
  'profile.delete': 'activity.profileDelete',
  'backup.create': 'activity.backupCreate',
  'backup.restore': 'activity.backupRestore',
  'backup.delete': 'activity.backupDelete',
  'backup.cleanup': 'activity.backupCleanup',
  'limits.refresh': 'activity.limitsRefresh',
  'api.key.create': 'activity.apiCreate',
  'api.key.delete': 'activity.apiDelete',
  'codex.open': 'activity.codexOpen'
}

const logResults: Record<string, TranslationKey> = {
  success: 'activity.success',
  partial: 'activity.partial',
  failed: 'activity.failed'
}

type Props = { actions: Actions; t: Translator; language: Language }

export function BackupsPage({ actions, t, language, logDays, refresh }: Props & { logDays: number; refresh: () => Promise<BootstrapData | null> }) {
  const [tab, setTab] = useState<'backups' | 'logs'>('backups')
  const [confirm, setConfirm] = useState<{ mode: 'restore' | 'delete'; backup: BackupSummary } | null>(null)
  const [exporting, setExporting] = useState(false)
  const backups = useBridgeQuery<BackupSummary[]>('getBackups')
  const logs = useBridgeQuery<ActivityLogEntry[]>('listLogs', 15_000)
  const savedStates = useBridgeQuery<BootstrapData['settings']>('getSettings', 5_000, tab === 'logs' ? undefined : null)
  const snapshot = savedStates.data?.chatSnapshot ?? null
  const query = tab === 'backups' ? backups : logs

  function reload() {
    void query.reload()
    if (tab === 'logs') void savedStates.reload()
  }

  function show(mode: 'restore' | 'delete', backup: BackupSummary) {
    actions.reset()
    setConfirm({ mode, backup })
  }

  async function createBackup() {
    if (await actions.run('createBackup', undefined, t('backups.created'))) await backups.reload()
  }

  async function applyBackup() {
    if (!confirm) return
    const restore = confirm.mode === 'restore'
    if (await actions.run(restore ? 'restoreBackup' : 'deleteBackup', { id: confirm.backup.id }, t(restore ? 'backups.restored' : 'archive.deleted'))) {
      setConfirm(null)
      if (restore) await refresh()
      await backups.reload()
    }
  }

  async function exportLogs() {
    actions.reset()
    setExporting(true)
    try {
      const result = await window.codexSwitcher.saveLogs()
      if (result.error) actions.fail(t('activity.exportError'))
      else if (!result.canceled) actions.notify(t('activity.exported'))
    } catch {
      actions.fail(t('activity.exportError'))
    } finally {
      setExporting(false)
    }
  }

  return <section className="page-stack">
    <PageHeader title={t('archive.title')} tabs={
      <div className="segmented" role="group" aria-label={t('archive.sections')}>
        <button aria-pressed={tab === 'backups'} onClick={() => { actions.reset(); setTab('backups') }}><Archive size={15} />{t('backups.title')}</button>
        <button aria-pressed={tab === 'logs'} onClick={() => { actions.reset(); void logs.reload(true); setTab('logs') }}><ScrollText size={15} />{t('activity.title')}</button>
      </div>
    }>
      <button className="icon-button" title={t('common.refresh')} aria-label={t('common.refresh')} disabled={query.loading || tab === 'logs' && savedStates.loading} onClick={reload}>
        <RefreshCw size={15} className={query.loading ? 'spin' : ''} />
      </button>
      {tab === 'backups'
        ? <button className="button button--primary" disabled={actions.busy} onClick={() => void createBackup()}><Plus size={16} />{t('backups.create')}</button>
        : <button className="button" disabled={exporting || !logs.data?.length} onClick={() => void exportLogs()}><FileDown size={16} />{t('activity.export')}</button>}
      <HelpPopover label={t(tab === 'backups' ? 'archive.helpLabel' : 'activity.helpLabel')}>
        <strong>{t(tab === 'backups' ? 'archive.helpLabel' : 'activity.helpLabel')}</strong>
        <p>{t(tab === 'backups' ? 'archive.help' : 'activity.help')}</p>
      </HelpPopover>
    </PageHeader>
    {query.error !== null && <ErrorMessage t={t} retry={() => void query.reload()}>{query.error || t(tab === 'backups' ? 'backups.loadError' : 'activity.loadError')}</ErrorMessage>}
    {query.loading && !query.data && <Pending>{t('common.loadingBackend')}</Pending>}
    {tab === 'backups' && backups.data && (backups.data.length === 0 ? <div className="empty-inline">{t('backups.empty')}</div> : <div className="panel">
      {backups.data.map(backup => <article key={backup.id} className="backup-row record-row">
        <div className="row-copy">
          <strong title={backup.id}>{t(backup.kind === 'manual' ? 'archive.manual' : backup.kind === 'automatic' ? 'archive.automatic' : 'archive.copy')}</strong>
          <span>{formatDateTime(backup.createdAt, language)} <span aria-hidden="true">·</span> <code className="record-id">{backup.id}</code></span>
        </div>
        <span className={'status-pill status-pill--' + (backup.verified ? 'ready' : 'warning')}>{t(backup.verified ? 'archive.ready' : 'backups.verificationRequired')}</span>
        <div className="row-actions">
          <button className="button" disabled={actions.busy || !backup.verified} onClick={() => show('restore', backup)}>{t('backups.restore')}</button>
          <button className="icon-button icon-button--danger" aria-label={t('archive.deleteNamed', { id: backup.id })} title={t('archive.delete')}
            disabled={actions.busy} onClick={() => show('delete', backup)}><Trash2 size={16} /></button>
        </div>
      </article>)}
    </div>)}
    {tab === 'logs' && <>
      {savedStates.error !== null && <ErrorMessage t={t} retry={() => void savedStates.reload()}>{savedStates.error || t('common.operationFailed')}</ErrorMessage>}
      {savedStates.loading && !savedStates.data ? <Pending>{t('common.loadingBackend')}</Pending> :
        <ChatSnapshot snapshot={snapshot} language={language} t={t} />
      }
    </>}
    {tab === 'logs' && logs.data && (logs.data.length === 0 ? <div className="empty-inline">{t(logDays === 0 ? 'activity.disabled' : 'activity.empty')}</div> : <div className="panel">
      {logs.data.map((entry, index) => <article className="record-row log-row" key={entry.at + '-' + entry.event + '-' + index}>
        <div className="row-copy"><strong>{t(entry.event.startsWith('codex.launch.') ? 'activity.codexOpen' : logEvents[entry.event] ?? 'activity.unknownEvent')}</strong>
          <span>{formatDateTime(entry.at, language)}{entry.event.startsWith('codex.launch.') && ' · ' + entry.event.slice('codex.launch.'.length).split('.').join(' · ')}</span></div>
        <span className={'status-pill status-pill--' + (entry.result === 'success' ? 'ready' : entry.result === 'failed' ? 'missing' : 'warning')}>{t(logResults[entry.result] ?? 'activity.unknownResult')}</span>
      </article>)}
    </div>)}
    {confirm && <Confirm title={t(confirm.mode === 'restore' ? 'backups.restore' : 'archive.delete')}
      description={t(confirm.mode === 'restore' ? 'backups.restoreConfirm' : 'archive.deleteConfirm', { id: confirm.backup.id })}
      label={t(confirm.mode === 'restore' ? 'backups.restore' : 'common.delete')} actions={actions} t={t} danger={confirm.mode === 'delete'}
      onClose={() => { actions.reset(); setConfirm(null) }} onConfirm={() => void applyBackup()} />}
  </section>
}

function ChatSnapshot({ snapshot, language, t }: { snapshot: BootstrapData['settings']['chatSnapshot']; language: Language; t: Translator }) {
  return <details className="panel disclosure">
    <summary>{t('settings.savedChatStates')}{snapshot && ' · ' + formatDateTime(snapshot.capturedAt, language)}</summary>
    <div className="disclosure-body">
      <p>{t('settings.savedChatStatesDescription')}</p>
      {!snapshot?.chats.length && <p>{t('settings.noSavedChatStates')}</p>}
      {snapshot?.chats.map(chat => <div className="chat-state-row" key={chat.id}><div className="row-copy">
        <strong>{chat.title}</strong>
        <span>{chat.error || chat.turnStatus === 'failed' ? t('settings.chatFailed') : chat.activeFlags?.length ? t('settings.chatWaiting') : chat.status === 'active' ? t('settings.chatActive') : t('settings.chatSaved')}{chat.unread && ' · ' + t('settings.chatUnread')}</span>
        {chat.continuation && <span>{t(chat.continuation === 'sent' ? 'settings.chatResumed'
          : chat.continuation === 'alreadyStarted' ? 'settings.chatAlreadyStarted'
          : chat.continuation === 'skipped' ? 'settings.chatSkipped'
          : chat.continuation === 'unavailable' ? 'settings.chatUnavailable' : 'settings.chatUncertain')}</span>}
        {chat.error && <details><summary>{t('settings.chatError')}</summary><pre className="chat-error-detail">{chat.error}</pre></details>}
      </div></div>)}
    </div>
  </details>
}
