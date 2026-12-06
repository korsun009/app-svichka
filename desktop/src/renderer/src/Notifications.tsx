import { useCallback, useEffect, useId, useLayoutEffect, useRef, useState } from 'react'
import { ChevronDown, ChevronUp, CircleCheck, CircleX, Clock3, Info, TriangleAlert, X } from 'lucide-react'
import type { Translator } from './locales/i18n'
import type { SwitchChatDetail } from '../../shared/contracts'
import { chatResultRows } from '../../shared/switch-notice'

export type NoticeTone = 'success' | 'warning' | 'error' | 'working' | 'info'

export interface NoticeContent {
  chats?: SwitchChatDetail[]
  message: string
  tone: NoticeTone
  pinned?: boolean
  action?: { label: string; run: () => void }
  secondary?: { label: string; run: () => void }
  onDismiss?: () => void
  countdown?: { deadline: number; durationMs: number }
}

interface Notification extends NoticeContent {
  id: string
  expiresAt: number | null
}

export function useNotifications(seconds = 20) {
  const duration = useRef(seconds)
  duration.current = seconds
  const [items, setItems] = useState<Notification[]>([])
  const put = useCallback((id: string, content: NoticeContent) => {
    const updatedAt = Date.now()
    setItems(current => {
      const previous = current.find(entry => entry.id === id)
      const same = previous && previous.message === content.message && previous.tone === content.tone &&
        previous.pinned === content.pinned && previous.action?.label === content.action?.label &&
        previous.secondary?.label === content.secondary?.label && previous.countdown?.deadline === content.countdown?.deadline &&
        JSON.stringify(previous.chats) === JSON.stringify(content.chats)
      const expiresAt = same ? previous.expiresAt : content.pinned ? null : updatedAt + duration.current * 1000
      const item = { ...content, id, expiresAt }
      return previous ? current.map(entry => entry.id === id ? item : entry) : [item, ...current]
    })
  }, [])
  const notify = useCallback((message: string, tone: NoticeTone = 'success') => {
    put(crypto.randomUUID(), { message, tone })
  }, [put])
  const dismiss = useCallback((id: string) => setItems(current => current.filter(item => item.id !== id)), [])

  useEffect(() => {
    const next = Math.min(...items.map(item => item.expiresAt ?? Infinity))
    if (!Number.isFinite(next)) return
    const timer = window.setTimeout(() => {
      const now = Date.now()
      setItems(current => current.filter(item => item.expiresAt === null || item.expiresAt > now))
    }, Math.max(0, next - Date.now()))
    return () => window.clearTimeout(timer)
  }, [items])

  return { items, put, notify, dismiss }
}

const icons = { success: CircleCheck, warning: TriangleAlert, error: CircleX, working: Clock3, info: Info }

function ChatResults({ chats, t }: { chats: SwitchChatDetail[]; t: Translator }) {
  const [expanded, setExpanded] = useState(false)
  const id = useId()
  return <>
    <button className="button" aria-expanded={expanded} aria-controls={id} aria-label={t('notifications.chatResults')}
      title={t('notifications.chatResults')} onClick={() => setExpanded(!expanded)}>!</button>
    {expanded && <ul id={id} className="switch-chat-results">
      {chatResultRows(chats, t).map(row => <li key={row.id}><strong>{row.title}</strong><br/>{row.detail}</li>)}
    </ul>}
  </>
}

function Countdown({ countdown, t }: { countdown: NonNullable<NoticeContent['countdown']>; t: Translator }) {
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 200)
    return () => window.clearInterval(timer)
  }, [])
  const remaining = Math.max(0, countdown.deadline - now)
  const seconds = Math.ceil(remaining / 1000)
  const progress = Math.min(1, remaining / Math.max(1, countdown.durationMs))
  return <div className="notification-clock">
    <span>{t('notifications.countdown', { seconds })}</span>
    <div role="progressbar" aria-label={t('notifications.delay')} aria-valuemin={0} aria-valuemax={100}
      aria-valuenow={Math.round(progress * 100)} aria-valuetext={t('notifications.countdown', { seconds })}>
      <i style={{ transform: 'scaleX(' + progress + ')' }} />
    </div>
  </div>
}

export function NotificationStack({ items, dismiss, t }: {
  items: Notification[]; dismiss: (id: string) => void; t: Translator
}) {
  const [open, setOpen] = useState(false)
  const expanded = items.length > 1 && open
  const scroller = useRef<HTMLDivElement>(null)
  const list = useRef<HTMLDivElement>(null)
  const id = useId()
  const [fade, setFade] = useState({ top: false, bottom: false })
  const measure = useCallback(() => {
    const el = scroller.current
    if (!el) return
    const top = el.scrollTop > 1
    const bottom = el.scrollTop + el.clientHeight < el.scrollHeight - 1
    setFade(previous => previous.top === top && previous.bottom === bottom ? previous : { top, bottom })
  }, [])

  useEffect(() => { if (items.length < 2) setOpen(false) }, [items.length])
  useLayoutEffect(() => {
    if (!expanded) return
    measure()
    if (typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(measure)
    if (list.current) observer.observe(list.current)
    if (scroller.current) observer.observe(scroller.current)
    return () => observer.disconnect()
  }, [expanded, measure])
  useLayoutEffect(() => {
    if (scroller.current) scroller.current.scrollTop = 0
  }, [expanded, items[0]?.id])

  if (!items.length) return null
  const multiple = items.length > 1
  const toggleText = t(expanded ? 'notifications.collapse' : 'notifications.expand', { count: items.length })
  return <section className="notification-stack" data-expanded={expanded} data-multiple={multiple}
    data-layers={Math.min(items.length - 1, 2)} role="region" aria-label={t('notifications.title')}>
    {multiple && !expanded && <button className="notification-edges" aria-hidden="true" aria-expanded={false}
      aria-controls={id} tabIndex={-1} onClick={() => setOpen(true)}><i /><i /></button>}
    <div className="notification-frame" data-fade-top={expanded && fade.top} data-fade-bottom={expanded && fade.bottom}>
      <div className="notification-scroll" id={id} ref={scroller} onScroll={measure}>
        <div className="notification-list" ref={list}>
          {items.map((item, index) => {
            const hidden = !expanded && index > 0
            const Icon = icons[item.tone]
            return <div key={item.id} className="notification-row" data-hidden={hidden} inert={hidden} aria-hidden={hidden || undefined}>
              <div className="notification-row__clip">
                <article className={'notification-card notification-card--' + item.tone}>
                  <Icon size={17} strokeWidth={1.8} aria-hidden="true" />
                  <div className="notification-copy" key={item.message}>
                    <p role={item.tone === 'error' ? 'alert' : 'status'}>{item.message}</p>
                    {item.secondary && <button className="button" onClick={item.secondary.run}>{item.secondary.label}</button>}
                    {item.action && <button className="button button--primary" onClick={item.action.run}>{item.action.label}</button>}
                    {item.countdown && <Countdown countdown={item.countdown} t={t} />}
                    {Boolean(item.chats?.length) && <ChatResults chats={item.chats!} t={t} />}
                  </div>
                  {(!item.pinned || item.onDismiss) && <button className="icon-button notification-close" aria-label={t('common.closeNotice')}
                    onClick={() => item.onDismiss ? item.onDismiss() : dismiss(item.id)}><X size={14} /></button>}
                </article>
              </div>
            </div>
          })}
        </div>
      </div>
    </div>
    {multiple && <button className="icon-button notification-toggle" aria-label={toggleText} title={toggleText}
      aria-controls={id} aria-expanded={expanded} onClick={() => setOpen(value => !value)}>
      {expanded ? <ChevronDown size={15} /> : <ChevronUp size={15} />}
    </button>}
  </section>
}
