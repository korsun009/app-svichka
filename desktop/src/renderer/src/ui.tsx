import { useCallback, useEffect, useId, useRef, useState, type ReactNode } from 'react'
import { CircleAlert, LoaderCircle, TriangleAlert, X } from 'lucide-react'
import type { BackendCommand } from '../../shared/contracts'
import { translateServiceMessage, type Translator } from './locales/i18n'
import { VersionStamp } from './VersionStamp'
import type { NoticeTone } from './Notifications'

export async function readBridge<T>(command: BackendCommand): Promise<T> {
  const response = await window.codexSwitcher.invoke<T>(command)
  if (!response.ok || response.data === null) throw new Error(response.error ?? '')
  return response.data
}

export function useBridgeQuery<T>(command: BackendCommand, interval?: number, scope?: object | null) {
  const [resolvedScope, setResolvedScope] = useState(scope)
  const [data, setData] = useState<T | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const request = useRef(0)
  const pending = useRef(false)

  const reload = useCallback(async (background = false) => {
    if (scope === null || background && pending.current) return
    const id = ++request.current
    pending.current = true
    if (!background) setLoading(true)
    try {
      const next = await readBridge<T>(command)
      if (id === request.current) {
        setData(next)
        setError(null)
      }
    } catch (reason) {
      if (id === request.current) setError(reason instanceof Error ? reason.message : '')
    } finally {
      if (id === request.current) {
        pending.current = false
        setLoading(false)
      }
    }
  }, [command, scope])

  useEffect(() => {
    setData(null)
    setError(null)
    setLoading(scope !== null)
    setResolvedScope(scope)
    if (scope === null) return
    void reload()
    const timer = interval ? window.setInterval(() => { void reload(true) }, interval) : undefined
    return () => {
      ++request.current
      pending.current = false
      window.clearInterval(timer)
    }
  }, [reload, interval, scope])

  // Hide data from a previous scope immediately, before effects clean up.
  return { data: resolvedScope === scope ? data : null, loading: resolvedScope === scope ? loading : scope !== null,
    error: resolvedScope === scope ? error : null, reload, setData }
}

export type RunCommand = <T = unknown>(command: BackendCommand, payload?: unknown, success?: string, allowFailedData?: boolean) => Promise<{ data: T | null } | null>
export interface Actions {
  run: RunCommand
  busy: boolean
  error: string | null
  reset: () => void
  notify: (message: string, tone?: NoticeTone) => void
  fail: (message: string) => void
}

export function useBridgeActions(t: Translator, notify: Actions['notify']) {
  const locked = useRef(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const reset = useCallback(() => setError(null), [])
  function fail(message: string) {
    const localized = translateServiceMessage(message, t)
    setError(localized)
    notify(localized, 'error')
  }

  const run: RunCommand = async <T,>(command: BackendCommand, payload?: unknown, success?: string, allowFailedData = false) => {
    if (locked.current) return null
    locked.current = true
    setBusy(true)
    reset()
    try {
      const response = await window.codexSwitcher.invoke<T>(command, payload)
      const result = response.data as { success?: boolean; message?: string } | null
      if (!response.ok || !allowFailedData && result?.success === false) {
        fail(response.error || result?.message || t('common.operationFailed'))
        return null
      }
      const message = success ?? result?.message
      if (message) notify(message)
      return { data: response.data }
    } catch (reason) {
      fail(reason instanceof Error && reason.message ? reason.message : t('common.operationFailed'))
      return null
    } finally {
      locked.current = false
      setBusy(false)
    }
  }

  return { run, busy, error, reset, notify, fail }
}

export function PageHeader({ title, description, children, tabs }: { title: string; description?: string; children?: ReactNode; tabs?: ReactNode }) {
  return <header className="page-header">
    <div className="page-header__row">
      <div><h1>{title}</h1>{description && <p>{description}</p>}</div>
      {children && <div className="header-actions">{children}</div>}
    </div>
    {tabs && <div className="page-header__tabs">{tabs}</div>}
    <VersionStamp />
  </header>
}

export function Pending({ children }: { children: ReactNode }) {
  return <p className="loading-strip" role="status"><LoaderCircle size={16} className="spin" />{children}</p>
}

export function ErrorMessage({ children, retry, t }: { children: ReactNode; retry?: () => void; t: Translator }) {
  return <div className="error-banner" role="alert">
    <TriangleAlert size={16} /><span>{typeof children === 'string' ? translateServiceMessage(children, t) : children}</span>
    {retry && <button className="button button--quiet" onClick={retry}>{t('common.retry')}</button>}
  </div>
}

export function Dialog({ title, children, onClose, busy, error, t }: {
  title: string; children: ReactNode; onClose: () => void; busy?: boolean; error?: string | null; t: Translator
}) {
  const id = useId()
  const dialog = useRef<HTMLDialogElement>(null)
  useEffect(() => {
    const element = dialog.current
    element?.showModal()
    element?.querySelector<HTMLElement>('[data-initial-focus]')?.focus({ preventScroll: true })
    return () => { element?.close() }
  }, [])

  return <dialog className="app-dialog" ref={dialog} aria-labelledby={id} onCancel={event => { event.preventDefault(); if (!busy) onClose() }}>
    <div className="dialog-inner">
      <header className="dialog-heading"><h2 id={id}>{title}</h2><button className="icon-button" disabled={busy} aria-label={t('common.close')} title={t('common.close')} onClick={onClose}><X size={18} /></button></header>
      {error && <ErrorMessage t={t}>{error}</ErrorMessage>}
      {children}
    </div>
  </dialog>
}

export function Confirm({ title, description, label, onClose, onConfirm, actions, t, danger = true }: {
  title: string; description: string; label: string; onClose: () => void; onConfirm: () => void; actions: Actions; t: Translator; danger?: boolean
}) {
  return <Dialog title={title} onClose={onClose} busy={actions.busy} error={actions.error} t={t}>
    <p className="dialog-copy">{description}</p>
    <div className="dialog-actions">
      <button className="button" data-initial-focus disabled={actions.busy} onClick={onClose}>{t('common.cancel')}</button>
      <button className={danger ? 'button button--danger' : 'button button--primary'} disabled={actions.busy} onClick={onConfirm}>{label}</button>
    </div>
  </Dialog>
}

export function HelpPopover({ label, children }: { label: string; children: ReactNode }) {
  const id = useId()
  const root = useRef<HTMLDivElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const [pinned, setPinned] = useState(false)
  const [hover, setHover] = useState(false)
  const [focused, setFocused] = useState(false)
  const open = pinned || hover || focused

  useEffect(() => {
    if (!open) return
    function dismiss(event: PointerEvent) {
      if (root.current?.contains(event.target as Node)) return
      setPinned(false)
      setHover(false)
      setFocused(false)
    }
    function escape(event: KeyboardEvent) {
      if (event.key !== 'Escape') return
      const heldFocus = root.current?.contains(document.activeElement)
      if (heldFocus && document.activeElement !== trigger.current) trigger.current?.focus()
      setPinned(false)
      setHover(false)
      setFocused(false)
    }
    document.addEventListener('pointerdown', dismiss)
    document.addEventListener('keydown', escape)
    return () => {
      document.removeEventListener('pointerdown', dismiss)
      document.removeEventListener('keydown', escape)
    }
  }, [open])

  return <div className="help-anchor" ref={root} onMouseEnter={() => setHover(true)} onMouseLeave={() => setHover(false)}
    onFocus={() => setFocused(true)} onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) setFocused(false) }}>
    <button ref={trigger} className="icon-button help-trigger" aria-label={label} aria-expanded={open} aria-controls={id}
      onClick={() => { setPinned(!pinned); if (pinned) { setHover(false); setFocused(false) } }}>
      <CircleAlert size={17} />
    </button>
    <div className="help-popover" id={id} hidden={!open}>{children}</div>
  </div>
}

export function SettingGroup({ title, children }: { title: string; children: ReactNode }) {
  return <section className="setting-group"><h2>{title}</h2><div className="panel">{children}</div></section>
}

export function SettingRow({ title, description, children }: { title: string; description?: string; children: ReactNode }) {
  return <div className="setting-row"><div className="row-copy"><strong>{title}</strong>{description && <span>{description}</span>}</div>
    <div className="row-actions">{children}</div>
  </div>
}
