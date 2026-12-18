import { useState } from 'react'
import { Cable, Clipboard, KeyRound, Monitor, Plus, Trash2 } from 'lucide-react'
import { PeersSettings } from './PeersSettings'
import { Dropdown } from './Dropdown'
import type { ApiAction, ApiGroup, BootstrapData, LocalApiAccess, LocalApiKey, LocalApiStatus, NewLocalApiKey, RemoteConnectionSummary, RemoteConnectionTestResult } from '../../shared/contracts'
import { formatDateTime, type Language, type Translator } from './locales/i18n'
import { Confirm, Dialog, ErrorMessage, PageHeader, Pending, useBridgeQuery, type Actions } from './ui'

type Props = { actions: Actions; t: Translator; language: Language }

export function ApiPage({ actions, t, language }: Props & { diagnostics: BootstrapData['diagnostics'] }) {
  const [tab, setTab] = useState<'keys' | 'integrations' | 'peers'>('keys')
  const [creating, setCreating] = useState(false)

  return <section className="page-stack">
    <PageHeader title={t('api.title')} tabs={<div className="segmented" role="group" aria-label={t('api.title')}>
      <button aria-pressed={tab === 'keys'} onClick={() => { actions.reset(); setTab('keys') }}><KeyRound size={15} />{t('api.keys')}</button>
      <button aria-pressed={tab === 'integrations'} onClick={() => { actions.reset(); setTab('integrations') }}><Cable size={15} />{t('api.integrations')}</button>
      <button aria-pressed={tab === 'peers'} onClick={() => { actions.reset(); setTab('peers') }}><Monitor size={15} />{t('peers.title')}</button>
    </div>}>
      <button className="button button--primary" disabled={actions.busy} onClick={() => { actions.reset(); setCreating(true) }}>
        <Plus size={16} />{t(tab === 'keys' ? 'api.create' : tab === 'peers' ? 'peers.add' : 'remote.addConnection')}
      </button>
    </PageHeader>
    {tab === 'peers'
      ? <PeersSettings actions={actions} t={t} creating={creating} closeCreate={() => setCreating(false)} />
      : tab === 'keys'
      ? <KeysTab actions={actions} t={t} language={language} creating={creating} closeCreate={() => setCreating(false)} />
      : <IntegrationsTab actions={actions} t={t} creating={creating} closeCreate={() => setCreating(false)} />}
  </section>
}

function useClipboard(t: Translator, notify: Actions['notify']) {
  const [copied, setCopied] = useState(false)
  const [copyError, setCopyError] = useState('')
  async function copy(value: string) {
    try {
      await navigator.clipboard.writeText(value)
      notify(t('api.copied'))
      setCopied(true)
      setCopyError('')
    } catch {
      setCopied(false)
      notify(t('api.copyError'), 'error')
      setCopyError(t('api.copyError'))
    }
  }
  return { copy, copied, copyError }
}

function KeysTab({ actions, t, language, creating, closeCreate }: Props & { creating: boolean; closeCreate: () => void }) {
  const keys = useBridgeQuery<LocalApiKey[]>('listApiKeys', 12_000)
  const status = useBridgeQuery<LocalApiStatus>('getApiStatus', 3_500)
  const [deleting, setDeleting] = useState<LocalApiKey | null>(null)
  const [created, setCreated] = useState<NewLocalApiKey | null>(null)
  const { copy, copied } = useClipboard(t, actions.notify)

  async function create(label: string, access: LocalApiAccess, groups: ApiGroup[]) {
    const result = await actions.run<NewLocalApiKey>('createApiKey', { label, access, groups }, '')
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
    {status.data && <ListenerSettings key={status.data.port} status={status.data} actions={actions} t={t} reload={status.reload} />}
    {status.data && <section className="api-address panel" aria-label={t('api.address')}>
      <div className="row-copy"><strong>{t('api.address')}</strong><code>{status.data.endpoint}</code></div>
      <span className={'status-pill status-pill--' + (running ? 'ready' : 'neutral')}>{t(running ? 'api.running' : 'api.stopped')}</span>
      <button className="icon-button" aria-label={t('api.copyAddress')} title={t(copied ? 'api.copied' : 'api.copyAddress')}
        onClick={() => void copy(status.data!.endpoint)}><Clipboard size={16} /></button>
    </section>}
    {status.error !== null && <ErrorMessage t={t} retry={() => void status.reload()}>{status.error || t('api.statusError')}</ErrorMessage>}
    {keys.error !== null && <ErrorMessage t={t} retry={() => void keys.reload()}>{keys.error || t('api.keysError')}</ErrorMessage>}
    {keys.loading && !keys.data && <Pending>{t('common.loadingBackend')}</Pending>}
    {keys.data && (keys.data.length === 0 ? <div className="empty-inline">{t('api.noKeys')}</div> : <div className="panel">
      {keys.data.map(key => <article key={key.id} className="record-row">
        <div className="row-copy"><strong title={key.label}>{key.label}</strong><span>{formatDateTime(key.createdAt, language)} · {(key.groups ?? []).map(g => t(`api.group.${g}`)).join(', ')}</span></div>
        <span className="status-pill">{t(key.access === 'control' ? 'api.control' : 'api.read')}</span>
        <button className="icon-button icon-button--danger" aria-label={t('api.revokeNamed', { label: key.label })} title={t('api.revoke')}
          disabled={actions.busy} onClick={() => { actions.reset(); setDeleting(key) }}><Trash2 size={16} /></button>
      </article>)}
    </div>)}
    {status.data && <details className="disclosure panel">
      <summary>{t('api.connectHelp')}</summary>
      <div className="disclosure-body api-instructions">
        <ol><li>{t('api.stepLocal')}</li><li>{t('api.stepGrant')}</li><li>{t('api.stepCall')}</li></ol>
        <code>curl.exe -H "Authorization: Bearer &lt;KEY&gt;" {status.data.endpoint}/catalog</code>
        <p>{t('api.stepNetwork')}</p><p>{t('api.stepWan')}</p>
      </div>
    </details>}
    {creating && <NewKeyDialog actions={actions} t={t} close={() => { actions.reset(); closeCreate() }} create={create} />}
    {created && <KeyReveal notify={actions.notify} secret={created.secret} t={t} close={() => setCreated(null)} />}
    {deleting && <Confirm title={t('api.revoke')} description={t('api.revokeConfirm', { label: deleting.label })} label={t('api.revoke')}
      actions={actions} t={t} onClose={() => { actions.reset(); setDeleting(null) }} onConfirm={() => void remove()} />}
  </>
}

function ListenerSettings({ status, actions, t, reload }: {
  status: LocalApiStatus; actions: Actions; t: Translator; reload: () => Promise<void>
}) {
  const [port, setPort] = useState(String(status.port))
  const valid = /^\d+$/.test(port) && Number(port) >= 1024 && Number(port) <= 65535
  async function save(enabled: boolean) {
    if (valid && await actions.run('configureApi', { enabled, port: Number(port) }, t('api.saved'))) await reload()
  }
  return <section className="record-row panel">
    <label className="field">{t('api.port')}<input type="number" min={1024} max={65535} value={port} onChange={event => setPort(event.target.value)} /></label>
    <button className="button" disabled={!valid || actions.busy || Number(port) === status.port} onClick={() => void save(status.enabled)}>{t('common.save')}</button>
    <label className="check-row"><input type="checkbox" checked={status.enabled} disabled={!valid || actions.busy} onChange={event => void save(event.target.checked)} />{t('api.enable')}</label>
  </section>
}

function GrantFields({ access, setAccess, groups, setGroups, t, companion }: {
  companion?: boolean
  access: LocalApiAccess; setAccess: (value: LocalApiAccess) => void; groups: ApiGroup[]; setGroups: (value: ApiGroup[]) => void; t: Translator
}) {
  const catalog = useBridgeQuery<ApiAction[]>('getApiCatalog')
  const available = [...new Set((catalog.data ?? []).map(a => a.group))]
    .filter(group => !companion || !['studio', 'studioConfig', 'pi'].includes(group))
  return <>
    <div className="field"><span>{t('api.access')}</span><Dropdown label={t('api.access')} value={access} options={[{ value: 'read', label: t('api.read') }, { value: 'control', label: t('api.control') }]} onChange={setAccess} /></div>
    <fieldset className="api-grant-groups"><legend>{t('api.groups')}</legend>{available.map(group => <label key={group} className="check-row">
      <input type="checkbox" checked={groups.includes(group)} onChange={event => setGroups(event.target.checked ? [...groups, group] : groups.filter(g => g !== group))} />
      {t(`api.group.${group}`)}</label>)}</fieldset>
    {catalog.error !== null && <ErrorMessage t={t} retry={() => void catalog.reload()}>{t('api.catalogError')}</ErrorMessage>}
  </>
}

function NewKeyDialog({ actions, t, close, create }: {
  actions: Actions; t: Translator; close: () => void; create: (label: string, access: LocalApiAccess, groups: ApiGroup[]) => Promise<void>
}) {
  const [label, setLabel] = useState('')
  const [access, setAccess] = useState<LocalApiAccess>('read')
  const [groups, setGroups] = useState<ApiGroup[]>(['runtime'])
  return <Dialog title={t('api.create')} busy={actions.busy} error={actions.error} onClose={close} t={t}>
    <form className="dialog-form" onSubmit={event => { event.preventDefault(); if (label.trim() && groups.length && !actions.busy) void create(label.trim(), access, groups) }}>
      <label className="field">{t('api.name')}<input data-initial-focus value={label} maxLength={80} onChange={event => setLabel(event.target.value)} required /></label>
      <GrantFields {...{ access, setAccess, groups, setGroups, t }} />
      <div className="dialog-actions">
        <button className="button" type="button" disabled={actions.busy} onClick={close}>{t('common.cancel')}</button>
        <button className="button button--primary" type="submit" disabled={actions.busy || !label.trim() || !groups.length}>{t('common.create')}</button>
      </div>
    </form>
  </Dialog>
}

function KeyReveal({ secret, t, close, notify }: { secret: string; t: Translator; close: () => void; notify: Actions['notify'] }) {
  const { copy, copied, copyError } = useClipboard(t, notify)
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

type ConnectionInput = { displayName: string; access: LocalApiAccess; groups: ApiGroup[]; endpoint: string; token: string }

function IntegrationsTab({ actions, t, creating, closeCreate }: {
  actions: Actions; t: Translator; creating: boolean; closeCreate: () => void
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
    <details className="disclosure panel"><summary>{t('api.companionGuide')}</summary><div className="disclosure-body api-instructions">
      <ol><li>{t('api.serverStart')} <code>docker compose up -d --build</code></li>
        <li>{t('api.serverHttps')}</li><li>{t('api.serverDevice')} <code>docker compose exec companion python service.py device Office</code></li>
        <li>{t('api.serverPair')}</li><li>{t('api.serverClient')} <code>docker compose exec companion python service.py client &lt;DEVICE_ID&gt; control settings</code></li>
        <li>{t('api.serverUse')} <code>GET /v1/devices/&lt;DEVICE_ID&gt;/state</code></li></ol>
      <p>{t('api.serverQueue')}</p><p>{t('api.serverRevoke')} <code>docker compose exec companion python service.py revoke &lt;ID&gt;</code></p>
    </div></details>
    {connections.error !== null && <ErrorMessage t={t} retry={() => void connections.reload()}>{connections.error || t('remote.connectionsLoadError')}</ErrorMessage>}
    {connections.loading && !connections.data && <Pending>{t('common.loadingBackend')}</Pending>}
    {connections.data && (connections.data.length === 0 ? <div className="empty-inline">{t('remote.noConnections')}</div> : <div className="panel">
      {connections.data.map(connection => <article className="record-row connection-row" key={connection.id}>
        <div className="row-copy"><strong title={connection.displayName}>{connection.displayName}</strong><span title={connection.endpoint}>{connection.endpoint}</span></div>
        <span className="status-pill">{t(connection.access === 'control' ? 'api.control' : 'api.read')} · {(connection.groups ?? []).map(g => t(`api.group.${g}`)).join(', ')}</span>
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
  const [access, setAccess] = useState<LocalApiAccess>('read')
  const [groups, setGroups] = useState<ApiGroup[]>(['runtime'])
  const [endpoint, setEndpoint] = useState('')
  const [token, setToken] = useState('')
  const valid = Boolean(displayName.trim() && /^https:\/\//i.test(endpoint.trim()) && groups.length && /^svd_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$/.test(token.trim()))

  return <Dialog title={t('remote.addConnection')} busy={actions.busy} error={actions.error} onClose={close} t={t}>
    <form className="dialog-form" onSubmit={event => {
      event.preventDefault()
      if (valid && !actions.busy) void create({ displayName: displayName.trim(), access, groups, endpoint: endpoint.trim(), token: token.trim() })
    }}>
      <label className="field">{t('remote.connectionName')}<input data-initial-focus value={displayName} maxLength={80} onChange={event => setDisplayName(event.target.value)} required /></label>
      <GrantFields companion {...{ access, setAccess, groups, setGroups, t }} />
      <label className="field">{t('api.serverUrl')}<input type="url" placeholder="https://svichka.example/" value={endpoint} onChange={event => setEndpoint(event.target.value)} required /></label>
      <label className="field">{t('api.deviceKey')}<input type="password" autoComplete="new-password" value={token} onChange={event => setToken(event.target.value)} required /></label>
      <div className="dialog-actions">
        <button className="button" type="button" disabled={actions.busy} onClick={close}>{t('common.cancel')}</button>
        <button className="button button--primary" type="submit" disabled={!valid || actions.busy}>{t('common.create')}</button>
      </div>
    </form>
  </Dialog>
}
