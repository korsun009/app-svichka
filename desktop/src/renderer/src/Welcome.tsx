import { useEffect, useRef, useState } from 'react'
import { version } from '../../../package.json'
import type { Translator } from './locales/i18n'
export function Welcome({ ready, upgrade, t }: { ready: boolean; upgrade: boolean; t: Translator }) {
  const [mode, set] = useState<'first' | 'changed' | null>(null)
  const ref = useRef<HTMLDialogElement>(null)
  useEffect(() => {
    if (!ready || !window.codexSwitcher.welcomeEnabled) return
    const prior = localStorage.getItem('svichka.welcomeVersion')
    if (prior === version) return
    const pendingKey = 'svichka.welcomeMode.' + version
    const savedMode = localStorage.getItem(pendingKey)
    const nextMode = savedMode === 'first' || savedMode === 'changed'
      ? savedMode
      : prior || upgrade || window.codexSwitcher.welcomeUpgrade ? 'changed' : 'first'
    localStorage.setItem(pendingKey, nextMode)
    set(nextMode)
  }, [ready, upgrade])
  useEffect(() => {
    const dialog = ref.current
    if (dialog && !dialog.open) dialog.showModal()
    return () => dialog?.close()
  }, [mode])
  const close = () => {
    localStorage.setItem('svichka.welcomeVersion', version)
    localStorage.removeItem('svichka.welcomeMode.' + version)
    set(null)
  }
  return mode ? (
    <dialog ref={ref} className="release-notes-dialog" onCancel={close}>
      <header>
        <h2>{t(mode === 'first' ? 'v4.welcome' : 'v4.changes', { version })}</h2>
      </header>
      <div>{t(mode === 'first' ? 'v4.intro' : 'v4.highlights')}</div>
      <footer>
        <button className="button button--primary" onClick={close}>
          {t('v4.open')}
        </button>
      </footer>
    </dialog>
  ) : null
}
