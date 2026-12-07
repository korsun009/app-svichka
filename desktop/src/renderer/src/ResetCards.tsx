import { useEffect, useRef, useState } from 'react'
import { Archive, CalendarClock, ExternalLink, History } from 'lucide-react'
import type { ResetBoard, ResetCard } from '../../shared/reset-announcements'
import { formatDateTime, localeByLanguage, type Language, type Translator } from './locales/i18n'
import { resetClock } from './time-zone'
import { ErrorMessage, Pending, type Actions, useBridgeQuery } from './ui'

const secondsPerDay = 86_400
function Countdown({ when, t, language }: { when: string; t: Translator; language: Language }) {
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000)
    return () => window.clearInterval(timer)
  }, [])
  const { seconds, dateOnly, duringDate } = resetClock(when, now)
  if (duringDate) return <strong>{t('resets.duringDay')}</strong>
  if (!seconds) return <strong>{t('resets.elapsed')}</strong>
  if (dateOnly) {
    const days = new Intl.NumberFormat(localeByLanguage[language], { style: 'unit', unit: 'day', unitDisplay: 'long' })
      .format(Math.ceil(seconds / secondsPerDay))
    return <strong>{t('resets.approximate', { duration: days })}</strong>
  }
  const clock = [Math.floor(seconds / 3600) % 24, Math.floor(seconds / 60) % 60, seconds % 60]
    .map(n => String(n).padStart(2, '0')).join(':')
  const days = Math.floor(seconds / secondsPerDay)
  const duration = days ? new Intl.NumberFormat(localeByLanguage[language], { style: 'unit', unit: 'day', unitDisplay: 'short' }).format(days) + ' ' + clock : clock
  return <strong>{t('resets.countdown', { duration })}</strong>
}

function ScheduledTime({ when, language, t }: { when: string; language: Language; t: Translator }) {
  if (when.length !== 10) return <time dateTime={when}>{formatDateTime(when, language)}</time>
  // The announcement means the entire UTC day. Show both boundaries in the selected zone.
  const start = Date.parse(when + 'T00:00:00Z')
  const formatted = (time: number) => formatDateTime(new Date(time).toISOString(), language)
  return <time dateTime={when}>{t('resets.dayRange', { start: formatted(start), end: formatted(start + 86_399_999) })}</time>
}

function Announcement({ card, t, language, actions, reload, onArchived }: {
  onArchived?: (id: string) => void
  card: ResetCard; t: Translator; language: Language; actions: Actions; reload: () => Promise<void>
}) {
  const [confirm, setConfirm] = useState(false)
  const a = card.announcement
  const age = resetClock(a.scheduledUtc, Date.now())
  const messageLang = a.messages[language] ? language : 'en'
  const waits = card.accounts.filter(account => account.state === 'waiting' || account.state === 'unavailable')
  return <article className="reset-card" id={'reset-' + a.id}>
    <header><span className="reset-icon">{card.archivedAt ? <History size={21} /> : <CalendarClock size={21} />}</span>
      <div><h2>{t(`resets.kind_${a.kind}`)}</h2><ScheduledTime when={a.scheduledUtc} language={language} t={t} /></div>
      <span className={'reset-probability reset-probability--' + a.probability}>{t(`resets.${a.probability}`)}</span>
    </header>
    {!card.archivedAt && <div className="reset-clock"><Countdown when={a.scheduledUtc} language={language} t={t} /></div>}
    <p className="reset-message">{a.messages[messageLang]?.map((part, index) => part.href
      ? <a href={part.href} key={index} onClick={event => {
        event.preventDefault()
        void actions.run('openResetSource', { id: a.id, language: messageLang, index })
      }}>{part.text}<ExternalLink size={11} /></a> : <span key={index}>{part.text}</span>)}</p>
    <p className="reset-status">{t(`resets.execution_${a.execution}`)}</p>
    {a.execution === 'reported' && waits.length > 0 && <p>{t('resets.waitingDetail')}</p>}
    {a.execution === 'unconfirmed' && (card.archivedAt || !age.seconds && !age.duringDate) && <p>{t('resets.unconfirmedDetail')}</p>}
    {card.accounts.length > 0 && <ul className="reset-accounts">{card.accounts.map(account => <li key={account.name}>
      <strong>{account.displayName}</strong> <span data-state={account.state}>{t(`resets.account_${account.state}`)}
        {account.observedAt && ' · ' + formatDateTime(account.observedAt, language)}</span>
    </li>)}</ul>}
    {card.archivedAt && <p>{t(card.forced ? 'resets.archivedManual' : 'resets.archivedAuto', { date: formatDateTime(card.archivedAt, language) })}</p>}
    {!card.archivedAt && a.placement === 'history' && <div className="reset-archive">
      {confirm ? <><span>{t('resets.freezeWarning')}</span><button className="button" onClick={() => setConfirm(false)}>{t('common.cancel')}</button>
        <button className="button button--danger" disabled={actions.busy} onClick={async () => {
          if (await actions.run('archiveResetAnnouncement', { id: a.id })) {
            onArchived?.(a.id)
            setConfirm(false)
            await reload()
          }
        }}>{t('resets.confirmArchive')}</button></> :
        <button className="button" onClick={() => setConfirm(true)}><Archive size={14} />{t('resets.forceArchive')}</button>}
    </div>}
  </article>
}

export function ResetCards({ history, language, t, actions, target, onArchived }: {
  onArchived?: (id: string) => void
  history: boolean; language: Language; t: Translator; actions: Actions; target: string | null
}) {
  const query = useBridgeQuery<ResetBoard>('getResetAnnouncements', 8000)
  const cards = query.data?.[history ? 'history' : 'current'] ?? []
  const focused = useRef<string | null>(null)
  useEffect(() => {
    if (!target || target === focused.current) return
    const card = document.getElementById('reset-' + target)
    if (card) { card.scrollIntoView?.({ block: 'center' }); focused.current = target }
  }, [target, query.data])
  return <>{query.error !== null && <ErrorMessage t={t} retry={() => void query.reload()}>{t('resets.loadError')}</ErrorMessage>}
    {query.loading && !query.data ? <Pending>{t('common.loadingBackend')}</Pending> : cards.length === 0 && query.error === null ?
      <div className="empty-state"><span className="empty-icon">{history ? <History /> : <CalendarClock />}</span>
        <h2>{t(history ? 'resets.emptyHistory' : 'resets.emptyCurrent')}</h2></div> : null}
    {cards.map(card => <Announcement onArchived={onArchived} key={card.announcement.id} card={card} t={t} language={language} actions={actions} reload={query.reload} />)}
  </>
}

