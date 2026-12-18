import { useEffect, useState } from 'react'
import { CircleGauge, Clock3, RefreshCw, TriangleAlert } from 'lucide-react'
import type { ProfileLimits, ProfileSummary } from '../../shared/contracts'
import { formatDateTime, type Language, type Translator } from './locales/i18n'
import { ProfileIcon } from './ProfilesPage'
import { ResetCards } from './ResetCards'
import './limits.css'
import { exhausted, UsageMeters } from './UsageMeters'
import { ErrorMessage, PageHeader, Pending, type Actions } from './ui'

export function LimitsPage({ profiles, limits, query, t, language, actions, onArchived }: {
  onArchived?: (id: string) => void
  profiles: ProfileSummary[]; limits: ProfileLimits[]; t: Translator; language: Language; actions: Actions
  query: { loading: boolean; error: string | null; reload: () => Promise<void> }
}) {
  const [tab, setTab] = useState<'limits' | 'resets'>('limits')
  const [history, setHistory] = useState(false)
  const [target, setTarget] = useState<string | null>(null)
  useEffect(() => {
    const open = (event: Event) => {
      const id: unknown = (event as CustomEvent).detail
      setTab('resets'); setHistory(false); setTarget(typeof id === 'string' ? id : null)
    }
    window.addEventListener('svichka:open-reset', open)
    return () => window.removeEventListener('svichka:open-reset', open)
  }, [])
  const byName = new Map(profiles.map(profile => [profile.name, profile]))

  async function refresh() {
    if (await actions.run('refreshLimits')) await query.reload()
  }

  return <section className="page-stack">
    <PageHeader title={t('limits.title')} tabs={<div className="reset-tabs">
      <div className="segmented" role="group" aria-label={t('limits.title')}>
        <button aria-pressed={tab === 'limits'} onClick={() => setTab('limits')}>{t('resets.limits')}</button>
        <button aria-pressed={tab === 'resets'} onClick={() => setTab('resets')}>{t('resets.title')}</button>
      </div>
      {tab === 'resets' && <div className="segmented" role="group" aria-label={t('resets.title')}>
        <button aria-pressed={!history} onClick={() => setHistory(false)}>{t('resets.current')}</button>
        <button aria-pressed={history} onClick={() => setHistory(true)}>{t('resets.history')}</button>
      </div>}
    </div>}>
      {tab === 'limits' && <button className="button" disabled={actions.busy || query.loading} onClick={() => void refresh()}>
        <RefreshCw size={15} />{t('common.refresh')}
      </button>}
    </PageHeader>
    {tab === 'resets' ? <ResetCards onArchived={onArchived} history={history} language={language} t={t} actions={actions} target={target} /> : <>
    {query.error !== null && <ErrorMessage t={t} retry={() => void query.reload()}>{query.error || t('limits.loadError')}</ErrorMessage>}
    {query.loading && limits.length === 0 ? <Pending>{t('limits.loading')}</Pending> : limits.length === 0 && query.error === null ? <div className="empty-state">
      <span className="empty-icon"><CircleGauge size={25} strokeWidth={1.65} /></span>
      <h2>{t('limits.emptyTitle')}</h2><p>{t('limits.empty')}</p>
    </div> : null}
    {limits.length > 0 && <div className="limit-grid">{limits.map(item => {
      const profile = byName.get(item.name)
      const hasWindows = Boolean(item.fiveHour || item.weekly || item.monthly || item.hasUnrecognizedWindows)
      const cached = hasWindows || Boolean(item.fetchedAt)
      const waiting = !item.success && !cached && !item.fetchedAt && !item.error
      return <article className="limit-card" data-exhausted={exhausted(item)} key={item.name}>
        <header className="limit-card__head">
          <ProfileIcon value={profile?.icon} size={18} />
          <div className="row-copy"><h2 title={profile?.displayName ?? item.displayName}>{profile?.displayName ?? item.displayName}</h2>
            {item.fetchedAt && <span>{t('limits.fetchedAt', { date: formatDateTime(item.fetchedAt, language) })}</span>}
          </div>
          <span className="plan-badge" data-known={Boolean(item.planName)}>{item.planName === 'Free' ? t('resets.free')
            : item.planName || t('resets.unknown')}</span>
        </header>
        {waiting ? <p className="limit-warning limit-warning--pending"><Clock3 size={14} />{t('limits.pending')}</p>
          : !item.success && <p className="limit-warning"><TriangleAlert size={14} />{t(cached ? 'limits.stale' : 'limits.unavailable')}</p>}
        {item.loginRequired && <p className="limit-warning">{t('automation.loginRequired')}</p>}
        {item.greetingStatus && <p className="limit-warning limit-warning--pending">{t(`automation.${item.greetingStatus}`)}</p>}
        {hasWindows ? <UsageMeters usage={item} t={t} language={language} />
          : item.success && <p className="limit-warning limit-warning--pending">{t('limits.noWindows')}</p>}
        {item.banked && <div className="banked-credits"><strong>{t('resets.bankedCount', { count: item.banked.availableCount })}</strong>
          {item.banked.credits?.map((credit, index) => <p key={index}>
            {credit.grantedAt ? t('resets.granted', { date: formatDateTime(credit.grantedAt, language) }) : t('resets.grantUnknown')}
            <br />{credit.expiresAt ? t('resets.expires', { date: formatDateTime(credit.expiresAt, language) }) : t('resets.expiryUnknown')}
          </p>)}
          {item.banked.availableCount > 0 && !item.banked.credits?.length && <p>{t('resets.datesUnknown')}</p>}
        </div>}
      </article>
    })}</div>}
    </>}
  </section>
}
