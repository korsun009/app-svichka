import { CircleGauge, Clock3, RefreshCw, TriangleAlert } from 'lucide-react'
import type { LimitWindow, ProfileLimits, ProfileSummary } from '../../shared/contracts'
import { formatDateTime, type Language, type Translator } from './locales/i18n'
import { ProfileIcon } from './ProfilesPage'
import { ErrorMessage, PageHeader, Pending, useBridgeQuery, type Actions } from './ui'

export function LimitsPage({ profiles, t, language, actions }: {
  profiles: ProfileSummary[]; t: Translator; language: Language; actions: Actions
}) {
  const query = useBridgeQuery<ProfileLimits[]>('getLimits', 15_000)
  const limits = query.data ?? []

  async function refresh() {
    if (await actions.run('refreshLimits')) await query.reload()
  }

  return <section className="page-stack">
    <PageHeader title={t('limits.title')} description={t('limits.background')}>
      <button className="button" disabled={actions.busy || query.loading} onClick={() => void refresh()}>
        <RefreshCw size={15} />{t('common.refresh')}
      </button>
    </PageHeader>
    {query.error !== null && <ErrorMessage t={t} retry={() => void query.reload()}>{query.error || t('limits.loadError')}</ErrorMessage>}
    {query.loading && limits.length === 0 ? <Pending>{t('limits.loading')}</Pending> : limits.length === 0 && query.error === null ? <div className="empty-state">
      <span className="empty-icon"><CircleGauge size={25} strokeWidth={1.65} /></span>
      <h2>{t('limits.emptyTitle')}</h2><p>{t('limits.empty')}</p>
    </div> : null}
    {limits.length > 0 && <div className="limit-grid">{limits.map(item => {
      const profile = profiles.find(candidate => candidate.name === item.name)
      const cached = Boolean(item.fiveHour || item.weekly)
      const waiting = !item.success && !cached && !item.fetchedAt && !item.error
      return <article className="limit-card" key={item.name}>
        <header className="limit-card__head">
          <ProfileIcon value={profile?.icon} size={18} />
          <div className="row-copy"><h2 title={profile?.displayName ?? item.displayName}>{profile?.displayName ?? item.displayName}</h2>
            {item.fetchedAt && <span>{t('limits.fetchedAt', { date: formatDateTime(item.fetchedAt, language) })}</span>}
          </div>
        </header>
        {waiting ? <p className="limit-warning limit-warning--pending"><Clock3 size={14} />{t('limits.pending')}</p>
          : !item.success && <p className="limit-warning"><TriangleAlert size={14} />{t(cached ? 'limits.stale' : 'limits.unavailable')}</p>}
        <div className="limit-card__windows">
          <LimitMeter title={t('limits.fiveHour')} limit={item.fiveHour} t={t} language={language} />
          <LimitMeter title={t('limits.weekly')} limit={item.weekly} t={t} language={language} />
        </div>
      </article>
    })}</div>}
  </section>
}

function LimitMeter({ title, limit, t, language }: { title: string; limit: LimitWindow | null; t: Translator; language: Language }) {
  const percent = limit && Number.isFinite(limit.percentLeft) ? Math.min(100, Math.max(0, limit.percentLeft)) : null
  const formattedPercent = percent === null ? '—' : new Intl.NumberFormat(language, { maximumFractionDigits: 1 }).format(percent) + '%'

  return <div className="limit-meter">
    <div className="limit-meter__label"><span>{title}</span><strong>{formattedPercent}</strong></div>
    {percent !== null
      ? <div className="limit-meter__track" role="progressbar" aria-label={t('limits.progressLabel', { title, percent: formattedPercent })}
        aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent}><span data-low={percent < 20} style={{ width: percent + '%' }} /></div>
      : <div className="limit-meter__track" aria-hidden="true" />}
    <div className="limit-meter__reset"><Clock3 size={14} />
      {limit?.resetAt ? <span>{t('limits.resetAt', { date: formatDateTime(limit.resetAt, language) })}</span> : <span>{t('limits.resetUnknown')}</span>}
    </div>
  </div>
}
