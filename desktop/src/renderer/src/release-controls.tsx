import { useCallback, useEffect, useRef, useState } from 'react'
import { APP_NAME } from '../../shared/branding'
import type { UpdateState } from '../../shared/contracts'
import type { Translator } from './locales/i18n'
import type { useNotifications } from './Notifications'
import { SettingRow } from './ui'

const id = 'switcher-release'

function updateError(t: Translator, state: UpdateState | null) {
  if (state?.errorStage === 'permissions') return t('settings.updatePermissionsError')
  if (state?.errorStage === 'prepare') return t('settings.updatePrepareError')
  return t('settings.updateError')
}

export function useReleaseControls({ put, dismiss, notify }: ReturnType<typeof useNotifications>, t: Translator) {
  const [state, setState] = useState<UpdateState | null>(null)
  const [busy, setBusy] = useState(false)
  const [failed, setFailed] = useState(false)

  useEffect(() => {
    let mounted = true
    let pending = false
    async function read() {
      if (pending) return
      pending = true
      try {
        const current = await window.codexSwitcher.updates.get()
        if (mounted) {
          setState(current)
          setFailed(false)
        }
      } catch { if (mounted) setFailed(true) }
      finally { pending = false }
    }
    void read()
    const timer = window.setInterval(() => void read(), 1_500)
    return () => { mounted = false; window.clearInterval(timer) }
  }, [])

  const perform = useCallback(async (action: 'check' | 'start') => {
    setBusy(true)
    setFailed(false)
    try {
      const next = await window.codexSwitcher.updates[action]()
      setState(next)
      if (action === 'start' && next.phase === 'error') notify(updateError(t, next), 'error')
    } catch {
      setFailed(true)
      notify(t('settings.updateError'), 'error')
    } finally { setBusy(false) }
  }, [notify, t])

  const unavailable = Boolean(state?.githubUnavailable)
  useEffect(() => {
    const key = 'github:unavailable'
    if (unavailable) put(key, { message: t('v4.githubOffline') + ' ' + t('v4.githubRetry'), tone: 'warning', pinned: true })
    else dismiss(key)
  }, [unavailable, put, dismiss, t])

  const version = state?.announcement
  useEffect(() => {
    if (!version) {
      dismiss(id)
      return
    }
    put(id, { message: [t('settings.updateNotice', { version }), state?.notes?.slice(0,320)].filter(Boolean).join(' · '), tone: 'info', pinned: true,
      action: { label: t('settings.updateAction'), run: () => void perform('start') },
      secondary: {label: t('v4.remindLater'), run: () => void window.codexSwitcher.updates.dismiss(version).then(setState).catch(() => notify(t('common.operationFailed'), 'error'))},
      onDismiss: () => void window.codexSwitcher.updates.dismiss(version).then(setState).catch(() => notify(t('common.operationFailed'), 'error')) })
  }, [version, state?.notes, dismiss, notify, perform, put, t])

  return { state, busy, failed, perform }
}

export type ReleaseControls = ReturnType<typeof useReleaseControls>

export function UpdateSettingsRow({ t, disabled, release: { state, busy, failed, perform } }: {
  t: Translator; disabled: boolean; release: ReleaseControls
}) {
  const [notesOpen, setNotesOpen] = useState(false)
  const available = Boolean(state?.availableVersion && (state.phase !== 'error' || state.errorStage))
  let description: string
  if (failed || state?.phase === 'error') description = updateError(t, failed ? null : state)
  else if (!state) description = t('common.loadingBackend')
  else if (state.phase === 'disabled') description = t('settings.updateDisabled')
  else if (state.phase === 'checking') description = t('settings.updateChecking')
  else if (state.phase === 'handing-off') description = t('settings.updateHandoff')
  else if (available) description = t('settings.updateAvailable', { version: state.availableVersion ?? '' })
  else if (state.phase === 'up-to-date') description = t('settings.updateCurrent', { version: state.currentVersion })
  else description = t('settings.updateIdle', { version: state.currentVersion })
  return <SettingRow title={APP_NAME} description={description}>
    {available && <button className="button" aria-label={t('v4.releaseNotes')} onClick={()=>setNotesOpen(true)}>!</button>}
    {notesOpen && <ReleaseNotes notes={state?.notes} close={()=>setNotesOpen(false)} t={t}/>}
    <button className={'button' + (available ? ' button--primary' : '')}
      disabled={disabled || busy || !state?.supported || state.phase === 'checking' || state.phase === 'handing-off'}
      onClick={() => void perform(available ? 'start' : 'check')}>
      {t(available ? 'settings.updateAction' : 'settings.checkUpdates')}
    </button>
  </SettingRow>
}

export function ReleaseNotes({notes,close,t}:{notes?:string;close:()=>void;t:Translator}) {
  const ref = useRef<HTMLDialogElement>(null)
  useEffect(() => { const dialog = ref.current; dialog?.showModal(); return () => dialog?.close() }, [])
  return <dialog className="release-notes-dialog" ref={ref} onCancel={close} aria-label={t('v4.releaseNotes')}>
    <header><h2>{t('v4.releaseNotes')}</h2><button className="button" onClick={close} aria-label={t('v4.close')}>×</button></header>
    <div>{notes?.trim() || t('v4.noNotes')}</div>
  </dialog>
}
