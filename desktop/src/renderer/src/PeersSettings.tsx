import { useState } from 'react'
import { Clipboard, Trash2 } from 'lucide-react'
import type { Translator } from './locales/i18n'
import { Confirm, Dialog, ErrorMessage, Pending, useBridgeQuery, type Actions } from './ui'

type Mode = 'direct' | 'companion'
export type Peer = { id: string; label: string; mode: Mode; endpoint: string }
type Listener = { enabled: boolean; address: string; port: number; fingerprint: string; apiEnabled: boolean; running: boolean }
type Props = { t: Translator; actions: Actions }
export type PeerOutcome = 'waiting' | 'done' | 'skipped' | 'denied' | 'missing' | 'ambiguous' | 'failed' | 'uncertain' | 'expired' | 'unavailable'

export function PeersSettings({ actions, t, creating, closeCreate }: Props & { creating: boolean; closeCreate: () => void }) {
  const peers = useBridgeQuery<Peer[]>('listPeers')
  const listener = useBridgeQuery<Listener>('getPeerListener', 4000)
  const [deleting, setDeleting] = useState<Peer | null>(null)
  async function check(peer: Peer) {
    const response = await actions.run<{ success: boolean; outcome: 'ready' | 'denied' | 'unavailable' | 'failed' }>(
      'testPeer', { id: peer.id }, '', true)
    if (!response?.data) return
    actions.notify(peer.label + ' · ' + t(`peers.${response.data.outcome}`), response.data.success ? 'success' : 'error')
  }

  return <>
    <p className="dialog-copy">{t('peers.description')}</p>
    {peers.error !== null && <ErrorMessage t={t} retry={() => void peers.reload()}>{t('peers.loadError')}</ErrorMessage>}
    {peers.loading && !peers.data && <Pending>{t('common.loadingBackend')}</Pending>}
    {peers.data && (peers.data.length === 0 ? <div className="empty-inline">{t('peers.empty')}</div> : <div className="panel">
      {peers.data.map(peer => <article key={peer.id} className="record-row">
        <div className="row-copy"><strong>{peer.label}</strong><span>{t(`peers.${peer.mode}`)} · {peer.endpoint}</span></div>
        <button className="button" disabled={actions.busy} onClick={() => void check(peer)}>{t('peers.check')}</button>
        <button className="icon-button icon-button--danger" disabled={actions.busy} title={t('common.delete')}
          aria-label={t('peers.removeNamed', { name: peer.label })} onClick={() => { actions.reset(); setDeleting(peer) }}><Trash2 size={16} /></button>
      </article>)}
    </div>)}
    {listener.error !== null && <ErrorMessage t={t} retry={() => void listener.reload()}>{t('api.statusError')}</ErrorMessage>}
    {listener.data && <LanSettings key={listener.data.address + listener.data.port} actions={actions} t={t} value={listener.data} reload={listener.reload} />}
    <details className="disclosure panel">
      <summary>{t('peers.companionHelp')}</summary>
      <div className="disclosure-body api-instructions">
        <p>{t('peers.enroll')}</p>
        <code>docker compose exec companion python service.py client &lt;DEVICE_ID&gt; control profiles</code>
        <p>{t('peers.queue')}</p>
      </div>
    </details>
    {creating && <NewPeer t={t} actions={actions} close={() => { actions.reset(); closeCreate() }} added={() => { closeCreate(); void peers.reload() }} />}
    {deleting && <Confirm title={t('peers.removeNamed', { name: deleting.label })} description={t('peers.removeHelp')}
      label={t('common.delete')} actions={actions} t={t} onClose={() => { actions.reset(); setDeleting(null) }}
      onConfirm={async () => {
        if (await actions.run('deletePeer', { id: deleting.id }, t('peers.removed'))) {
          setDeleting(null)
          await peers.reload()
        }
      }} />}
  </>
}

function LanSettings({ t, actions, value, reload }: Props & { value: Listener; reload: () => Promise<void> }) {
  const [address, setAddress] = useState(value.address)
  const [port, setPort] = useState(String(value.port))
  async function save(enabled: boolean) {
    if (await actions.run('configurePeerListener', { enabled, address: address.trim(), port: Number(port) }, t('api.saved'))) await reload()
  }
  async function copy(text: string) {
    try { await navigator.clipboard.writeText(text); actions.notify(t('api.copied')) }
    catch { actions.fail(t('api.copyError')) }
  }
  return <details className="disclosure panel" open={value.enabled || undefined}>
    <summary>{t('peers.incoming')} · {t(value.running ? 'api.running' : 'api.stopped')}</summary>
    <div className="disclosure-body api-instructions">
      <p>{t('peers.listenHelp')}</p>
      {!value.apiEnabled && <p>{t('peers.enableFirst')}</p>}
      {value.enabled ? <>
        <div className="record-row">
          <div className="row-copy"><strong>{t('peers.address')}</strong><code>https://{value.address}:{value.port}/v1</code></div>
          <button className="icon-button" aria-label={t('api.copyAddress')} onClick={() => void copy(`https://${value.address}:${value.port}/v1`)}><Clipboard size={16} /></button>
        </div>
        <div className="record-row">
          <div className="row-copy"><strong>{t('peers.pin')}</strong><code>{value.fingerprint}</code></div>
          <button className="icon-button" aria-label={t('peers.copyPin')} onClick={() => void copy(value.fingerprint)}><Clipboard size={16} /></button>
        </div>
        {value.apiEnabled && !value.running && <p>{t('peers.checkBind')}</p>}
        <button className="button" disabled={actions.busy} onClick={() => void save(false)}>{t('peers.turnOff')}</button>
      </> : <form className="record-row" onSubmit={event => { event.preventDefault(); void save(true) }}>
        <label className="field">{t('peers.localAddress')}<input placeholder="192.168.1.25" maxLength={15} required value={address} onChange={event => setAddress(event.target.value)} /></label>
        <label className="field">{t('peers.port')}<input type="number" min={1024} max={65535} required value={port} onChange={event => setPort(event.target.value)} /></label>
        <button type="submit" className="button" disabled={actions.busy || !value.apiEnabled || !address.trim()}>{t('peers.turnOn')}</button>
      </form>}
    </div>
  </details>
}

export function validPeerAddress(value: string, mode: Mode) {
  try {
    const url = new URL(value)
    return !url.username && !url.password && !url.search && !url.hash && url.port !== '0' &&
      (url.protocol === 'https:' || mode === 'direct' && url.protocol === 'http:' && ['127.0.0.1', '[::1]'].includes(url.hostname))
  } catch { return false }
}

function NewPeer({ actions, t, close, added }: Props & { close: () => void; added: () => void }) {
  const [mode, setMode] = useState<Mode>('direct')
  const [label, setLabel] = useState('')
  const [endpoint, setEndpoint] = useState('')
  const [key, setKey] = useState('')
  const [deviceId, setDeviceId] = useState('')
  const [pin, setPin] = useState('')
  const fingerprint = pin.replace(/[: ]/g, '')
  const direct = mode === 'direct'
  const valid = label.trim() && validPeerAddress(endpoint.trim(), mode) && (direct
    ? /^cas_[a-f0-9]{16}_[a-f0-9]{64}$/.test(key.trim()) && (!fingerprint || /^https:/i.test(endpoint.trim()) && /^[a-f0-9]{64}$/i.test(fingerprint))
    : /^svc_[a-f0-9]{32}_[A-Za-z0-9_-]{43}$/.test(key.trim()) && /^[a-f0-9]{32}$/.test(deviceId.trim()))
  async function create() {
    if (!valid || actions.busy) return
    if (await actions.run('createPeer', {
      mode, label: label.trim(), endpoint: endpoint.trim(), key: key.trim(), deviceId: deviceId.trim(), fingerprint
    }, t('peers.saved'))) added()
  }
  return <Dialog title={t('peers.add')} t={t} busy={actions.busy} error={actions.error} onClose={close}>
    <form className="dialog-form" onSubmit={event => { event.preventDefault(); void create() }}>
      <div className="segmented" role="group" aria-label={t('peers.mode')}>
        {(['direct', 'companion'] as const).map(item => <button key={item} type="button" aria-pressed={mode === item}
          onClick={() => {
            if (item === mode) return
            actions.reset(); setMode(item); setEndpoint(''); setKey(''); setPin(''); setDeviceId('')
          }}>{t(`peers.${item}`)}</button>)}
      </div>
      <p className="dialog-copy">{t(direct ? 'peers.directHelp' : 'peers.serverHelp')}</p>
      <label className="field">{t('peers.label')}<input data-initial-focus required maxLength={80} value={label} onChange={e => setLabel(e.target.value)} /></label>
      <label className="field">{t('peers.address')}<input type="url" required maxLength={1024} value={endpoint}
        placeholder={direct ? 'https://192.168.1.25:8767/v1' : 'https://svichka.example/'} onChange={e => setEndpoint(e.target.value)} /></label>
      {direct ? <label className="field">{t('peers.pin')}<input maxLength={100} spellCheck={false} value={pin} onChange={e => setPin(e.target.value)} />
        <span className="field-help">{t('peers.pinHelp')}</span></label>
        : <label className="field">{t('peers.deviceId')}<input required maxLength={32} spellCheck={false} value={deviceId} onChange={e => setDeviceId(e.target.value)} /></label>}
      <label className="field">{t('peers.key')}<input type="password" autoComplete="new-password" maxLength={128} required
        placeholder={direct ? 'cas_…' : 'svc_…'} value={key} onChange={e => setKey(e.target.value)} /></label>
      <div className="dialog-actions">
        <button type="button" className="button" disabled={actions.busy} onClick={close}>{t('common.cancel')}</button>
        <button type="submit" className="button button--primary" disabled={!valid || actions.busy}>{t('common.save')}</button>
      </div>
    </form>
  </Dialog>
}

export function PeerPicker({ t, peers, profile, close, activate, busy }: {
  t: Translator; peers: Peer[]; profile: string; close: () => void; activate: (ids: string[]) => void; busy: boolean
}) {
  const [ids, setIds] = useState<string[]>([])
  return <Dialog title={t('peers.pick', { name: profile })} t={t} busy={busy} onClose={close}>
    <p className="dialog-copy">{t('peers.pickHelp')}</p>
    <fieldset className="api-grant-groups">
      <legend>{t('peers.additional')}</legend>
      {peers.map(peer => <label key={peer.id} className="check-row">
        <input type="checkbox" checked={ids.includes(peer.id)} disabled={!ids.includes(peer.id) && ids.length >= 16}
          onChange={event => setIds(event.target.checked ? [...ids, peer.id] : ids.filter(id => id !== peer.id))} />
        {peer.label}
      </label>)}
    </fieldset>
    <div className="dialog-actions">
      <button className="button" disabled={busy} onClick={close}>{t('common.cancel')}</button>
      <button className="button button--primary" disabled={busy} onClick={() => activate(ids)}>{t(ids.length ? 'peers.confirm' : 'peers.here')}</button>
    </div>
  </Dialog>
}
