import { useState } from 'react'
import { Cable, Clipboard, KeyRound, Plus, Trash2 } from 'lucide-react'
import type { BootstrapData, LocalApiAccess, LocalApiKey, LocalApiStatus, NewLocalApiKey, RemoteConnectionSummary, RemoteConnectionTestResult } from '../../shared/contracts'
import { formatDateTime, type Language, type Translator } from './locales/i18n'
import { Confirm, Dialog, ErrorMessage, PageHeader, Pending, useBridgeQuery, type Actions } from './ui'

type Props = { actions: Actions; t: Translator; language: Language }

export function ApiPage({ actions, t, language, diagnostics }: Props & { diagnostics: BootstrapData['diagnostics'] }) {
  const [tab, setTab] = useState<'keys' | 'integrations'>('keys')
  const [creating, setCreating] = useState(false)

  return <section className="page-stack">
    <PageHeader title={t('api.title')}>
      <button className="button button--primary" disabled={actions.busy} onClick={() => { actions.reset(); setCreating(true) }}>
        <Plus size={16} />{t(tab === 'keys' ? 'api.create' : 'remote.addConnection')}
      </button>
    </PageHeader>
    <div className="segmented" role="group" aria-label={t('api.title')}>
      <button aria-pressed={tab === 'keys'} onClick={() => { actions.reset(); setTab('keys') }}><KeyRound size={15} />{t('api.keys')}</button>
      <button aria-pressed={tab === 'integrations'} onClick={() => { actions.reset(); setTab('integrations') }}><Cable size={15} />{t('api.integrations')}</button>
    </div>
    {tab === 'keys'
      ? <KeysTab actions={actions} t={t} language={language} creating={creating} closeCreate={() => setCreating(false)} />
      : <IntegrationsTab actions={actions} t={t} creating={creating} closeCreate={() => setCreating(false)} configured={diagnostics.remoteApiConfigured} />}
  </section>
}

function useClipboard(failure: string) {
  const [copied, setCopied] = useState(false)
  const [copyError, setCopyError] = useState('')
  async function copy(value: string) {
    try {
      await navigator.clipboard.writeText(value)
      setCopied(true)
      setCopyError('')
    } catch {
      setCopied(false)
      setCopyError(failure)
    }
  }
  return { copy, copied, copyError }
}

function KeysTab({ actions, t, language, creating, closeCreate }: Props & { creating: boolean; closeCreate: () => void }) {
  const keys = useBridgeQuery<LocalApiKey[]>('listApiKeys', 12_000)
  const status = useBridgeQuery<LocalApiStatus>('getApiStatus', 3_500)
  const [deleting, setDeleting] = useState<LocalApiKey | null>(null)
  const [created, setCreated] = useState<NewLocalApiKey | null>(null)
  const { copy, copied, copyError } = useClipboard(t('api.copyError'))

  async function create(label: string, access: LocalApiAccess) {
    const result = await actions.run<NewLocalApiKey>('createApiKey', { label, access }, '')
    if (!result?.data) return
    closeCreate()
    setCreated(result.data)
    await Promise.all([keys.reload(), status.reload()])
  }

  async function remove() {
    if (!deleting) return
    if (!await actions.run('deleteApiKey', { id: deleting.id }, t('api.revoked'))) return
    setDeleting(null)
    await Promise.all([keys.reload(), status.reload()])
  }

  const running = status.data?.running ?? false

  return <>
    {status.data && <section className="api-address panel" aria-label={t('api.address')}>
      <div className="row-copy"><strong>{t('api.address')}</strong><code>{status.data.endpoint}</code></div>
      <span className={'status-pill status-pill--' + (running ? 'ready' : 'neutral')}>{t(running ? 'api.running' : 'api.stopped')}</span>
      <button className="icon-button" aria-label={t('api.copyAddress')} title={t(copied ? 'api.copied' : 'api.copyAddress')}
        onClick={() => void copy(status.data!.endpoint)}><Clipboard size={16} /></button>
      {copied && <span className="sr-only" role="status">{t('api.copied')}</span>}
    </section>}
    {copyError && <ErrorMessage t={t}>{copyError}</ErrorMessage>}
    {status.error !== null && <ErrorMessage t={t} retry={() => void status.reload()}>{status.error || t('api.statusError')}</ErrorMessage>}
    {keys.error !== null && <ErrorMessage t={t} retry={() => void keys.reload()}>{keys.error || t('api.keysError')}</ErrorMessage>}
    {keys.loading && !keys.data && <Pending>{t('common.loadingBackend')}</Pending>}
    {keys.data && (keys.data.length === 0 ? <div className="empty-inline">{t('api.noKeys')}</div> : <div className="panel">
      {keys.data.map(key => <article key={key.id} className="record-row">
        <div className="row-copy"><strong title={key.label}>{key.label}</strong><span>{formatDateTime(key.createdAt, language)}</span></div>
        <span className="status-pill">{t(key.access === 'control' ? 'api.control' : 'api.read')}</span>
        <button className="icon-button icon-button--danger" aria-label={t('api.revokeNamed', { label: key.label })} title={t('api.revoke')}
          disabled={actions.busy} onClick={() => { actions.reset(); setDeleting(key) }}><Trash2 size={16} /></button>
      </article>)}
    </div>)}
    {status.data && <details className="disclosure panel">
      <summary>{t('api.connectHelp')}</summary>
      <div className="disclosure-body api-instructions">
        <p>{t('api.loopbackHelp')}</p>
        <code>curl.exe -H "Authorization: Bearer &lt;KEY&gt;" {status.data.endpoint}/status</code>
        <p><code>GET /status · GET /profiles · GET /limits</code></p>
        <p>{t('api.controlRoutes')} <code>POST /open · POST /switch {'{"name":"profile-id"}'}</code></p>
      </div>
    </details>}
    {creating && <NewKeyDialog actions={actions} t={t} close={() => { actions.reset(); closeCreate() }} create={create} />}
    {created && <KeyReveal secret={created.secret} t={t} close={() => setCreated(null)} />}
    {deleting && <Confirm title={t('api.revoke')} description={t('api.revokeConfirm', { label: deleting.label })} label={t('api.revoke')}
      actions={actions} t={t} onClose={() => { actions.reset(); setDeleting(null) }} onConfirm={() => void remove()} />}
  </>
}

function NewKeyDialog({ actions, t, close, create }: {
  actions: Actions; t: Translator; close: () => void; create: (label: string, access: LocalApiAccess) => Promise<void>
}) {
  const [label, setLabel] = useState('')
  const [access, setAccess] = useState<LocalApiAccess>('read')

  return <Dialog title={t('api.create')} busy={actions.busy} error={actions.error} onClose={close} t={t}>
    <form className="dialog-form" onSubmit={event => { event.preventDefault(); if (label.trim() && !actions.busy) void create(label.trim(), access) }}>
      <label className="field">{t('api.name')}<input data-initial-focus value={label} maxLength={80} onChange={event => setLabel(event.target.value)} required /></label>
      <label className="field">{t('api.access')}<select value={access} onChange={event => setAccess(event.target.value as LocalApiAccess)}>
        <option value="read">{t('api.read')}</option><option value="control">{t('api.control')}</option>
      </select></label>
      <p className="field-help">{t(access === 'read' ? 'api.readHelp' : 'api.controlHelp')}</p>
      <div className="dialog-actions">
        <button className="button" type="button" disabled={actions.busy} onClick={close}>{t('common.cancel')}</button>
        <button className="button button--primary" type="submit" disabled={actions.busy || !label.trim()}>{t('common.create')}</button>
      </div>
    </form>
  </Dialog>
}

function KeyReveal({ secret, t, close }: { secret: string; t: Translator; close: () => void }) {
  const { copy, copied, copyError } = useClipboard(t('api.copyError'))
  return <Dialog title={t('api.keyCreated')} onClose={close} t={t} error={copyError}>
    <p className="dialog-copy">{t('api.keyOnce')}</p>
    <label className="field">{t('api.keySecret')}
      <input data-initial-focus className="secret-field" value={secret} readOnly spellCheck={false} autoComplete="off" onFocus={event => event.target.select()} />
    </label>
    <div className="dialog-actions">
      <button className="button" onClick={() => void copy(secret)}><Clipboard size={16} />{t(copied ? 'api.copied' : 'api.copyKey')}</button>
      <button className="button button--primary" onClick={close}>{t('common.done')}</button>
    </div>
  </Dialog>
}

type ConnectionInput = { displayName: string; type: RemoteConnectionSummary['type']; endpoint: string; token: string }

function IntegrationsTab({ actions, t, creating, closeCreate, configured }: {
  actions: Actions; t: Translator; creating: boolean; closeCreate: () => void; configured: boolean
}) {
  const connections = useBridgeQuery<RemoteConnectionSummary[]>('listRemoteConnections')
  const [deleting, setDeleting] = useState<RemoteConnectionSummary | null>(null)

  async function create(input: ConnectionInput) {
    const result = await actions.run<RemoteConnectionSummary>('createRemoteConnection', input, t('remote.connectionAdded', { name: input.displayName }))
    if (!result?.data) return
    closeCreate()
    const connection = result.data
    connections.setData(current => [...(current ?? []), connection])
  }

  async function check(id: string) {
    const result = await actions.run<RemoteConnectionTestResult>('testRemoteConnection', { id }, '', true)
    if (!result?.data) return
    if (result.data.success) actions.notify(t('remote.connectionTestOk'))
    else actions.fail(t('remote.connectionTestFailed'))
  }

  async function remove() {
    if (!deleting) return
    if (!await actions.run('deleteRemoteConnection', { id: deleting.id }, t('remote.connectionDeleted'))) return
    connections.setData(current => current?.filter(connection => connection.id !== deleting.id) ?? [])
    setDeleting(null)
  }

  return <>
    <section className="record-row panel">
      <div className="row-copy"><strong>{t('api.legacy')}</strong><span>{t('api.legacyHelp')}</span></div>
      <span className={'status-pill status-pill--' + (configured ? 'ready' : 'neutral')}>{t(configured ? 'common.configured' : 'remote.tokenMissing')}</span>
    </section>
    {connections.error !== null && <ErrorMessage t={t} retry={() => void connections.reload()}>{connections.error || t('remote.connectionsLoadError')}</ErrorMessage>}
    {connections.loading && !connections.data && <Pending>{t('common.loadingBackend')}</Pending>}
    {connections.data && (connections.data.length === 0 ? <div className="empty-inline">{t('remote.noConnections')}</div> : <div className="panel">
      {connections.data.map(connection => <article className="record-row connection-row" key={connection.id}>
        <div className="row-copy"><strong title={connection.displayName}>{connection.displayName}</strong><span title={connection.endpoint}>{connection.endpoint}</span></div>
        {connection.hasToken && <span className="status-pill status-pill--ready">{t('remote.tokenProtected')}</span>}
        <div className="row-actions">
          <button className="button" disabled={actions.busy} onClick={() => void check(connection.id)}>{t('remote.testConnection')}</button>
          <button className="icon-button icon-button--danger" aria-label={t('api.deleteConnectionNamed', { name: connection.displayName })} title={t('remote.deleteConnection')}
            disabled={actions.busy} onClick={() => { actions.reset(); setDeleting(connection) }}><Trash2 size={16} /></button>
        </div>
      </article>)}
    </div>)}
    {creating && <NewConnectionDialog t={t} actions={actions} close={() => { actions.reset(); closeCreate() }} create={create} />}
    {deleting && <Confirm title={t('remote.deleteConnection')} description={t('remote.deleteConnectionConfirm', { name: deleting.displayName })}
      actions={actions} t={t} label={t('common.delete')} onClose={() => { actions.reset(); setDeleting(null) }} onConfirm={() => void remove()} />}
  </>
}

function NewConnectionDialog({ t, actions, close, create }: {
  t: Translator; actions: Actions; close: () => void; create: (input: ConnectionInput) => Promise<void>
}) {
  const [displayName, setDisplayName] = useState('')
  const [type, setType] = useState<RemoteConnectionSummary['type']>('generic')
  const [endpoint, setEndpoint] = useState('')
  const [token, setToken] = useState('')
  const valid = Boolean(displayName.trim() && endpoint.trim() && token.trim().length >= 8)

  return <Dialog title={t('remote.addConnection')} busy={actions.busy} error={actions.error} onClose={close} t={t}>
    <form className="dialog-form" onSubmit={event => {
      event.preventDefault()
      if (valid && !actions.busy) void create({ displayName: displayName.trim(), type, endpoint: endpoint.trim(), token: token.trim() })
    }}>
      <label className="field">{t('remote.connectionName')}<input data-initial-focus value={displayName} maxLength={80} onChange={event => setDisplayName(event.target.value)} required /></label>
      <label className="field">{t('remote.connectionType')}<select value={type} onChange={event => setType(event.target.value as RemoteConnectionSummary['type'])}>
        <option value="generic">{t('remote.typeGeneric')}</option><option value="telegram">{t('remote.typeTelegram')}</option><option value="webhook">{t('remote.typeWebhook')}</option>
      </select></label>
      <label className="field">{t('remote.connectionEndpoint')}<input type="url" placeholder="https://service.example/health" value={endpoint} onChange={event => setEndpoint(event.target.value)} required /></label>
      <label className="field">{t('remote.connectionToken')}<input type="password" autoComplete="new-password" value={token} onChange={event => setToken(event.target.value)} minLength={8} required /></label>
      <div className="dialog-actions">
        <button className="button" type="button" disabled={actions.busy} onClick={close}>{t('common.cancel')}</button>
        <button className="button button--primary" type="submit" disabled={!valid || actions.busy}>{t('common.create')}</button>
      </div>
    </form>
  </Dialog>
}
