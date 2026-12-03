import { useEffect, useState } from 'react'
import { Copy, Minus, Square, X } from 'lucide-react'
import type { Translator } from './locales/i18n'

export function TitleBar({ t }: { t: Translator }) {
  const [maximized, setMaximized] = useState(false)
  const controls = window.svichkaWindow
  useEffect(() => {
    if (!controls) return
    let received = false
    const unsubscribe = controls.onMaximized(value => { received = true; setMaximized(value) })
    void controls.isMaximized().then(value => { if (!received) setMaximized(value) })
    return () => { received = true; unsubscribe() }
  }, [controls])
  const maximize = t(maximized ? 'window.restore' : 'window.maximize')
  return <div className="window-caption">
    <div className="window-caption__drag" aria-hidden="true" />
    <button type="button" aria-label={t('window.minimize')} title={t('window.minimize')} onClick={() => void controls?.minimize()}><Minus /></button>
    <button type="button" aria-label={maximize} title={maximize} onClick={() => void controls?.toggleMaximize()}>{maximized ? <Copy /> : <Square />}</button>
    <button type="button" className="window-caption__close" aria-label={t('window.close')} title={t('window.close')} onClick={() => void controls?.close()}><X /></button>
  </div>
}
