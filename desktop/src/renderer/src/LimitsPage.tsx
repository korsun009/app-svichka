import { CircleGauge, Clock3, RefreshCw, TriangleAlert } from 'lucide-react'
import type { ProfileLimits, ProfileSummary } from '../../shared/contracts'
import { formatDateTime, type Language, type Translator } from './locales/i18n'
import { ProfileIcon } from './ProfilesPage'
import { UsageMeters } from './UsageMeters'
import { ErrorMessage, PageHeader, Pending, type Actions } from './ui'

export function LimitsPage({ profiles, limits, query, t, language, actions }: {
  profiles: ProfileSummary[]; limits: ProfileLimits[]; t: Translator; language: Language; actions: Actions
  query: { loading: boolean; error: string | null; reload: () => Promise<void> }
}) {
  const byName = new Map(profiles.map(profile => [profile.name, profile]))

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
      const profile = byName.get(item.name)
      const hasWindows = Boolean(item.fiveHour || item.weekly)
      const cached = hasWindows || Boolean(item.fetchedAt)
      const waiting = !item.success && !cached && !item.fetchedAt && !item.error
      return <article className="limit-card" key={item.name}>
        <header className="limit-card__head">
          <ProfileIcon value={profile?.icon} size={18} />
          <div className="row-copy"><h2 title={profile?.displayName ?? item.displayName}>{profile?.displayName ?? item.displayName}</h2>
            <span>{item.planName ? t('limits.plan', { name: item.planName }) : t('limits.unknownPlan')}</span>
            {item.fetchedAt && <span>{t('limits.fetchedAt', { date: formatDateTime(item.fetchedAt, language) })}</span>}
          </div>
        </header>
        {waiting ? <p className="limit-warning limit-warning--pending"><Clock3 size={14} />{t('limits.pending')}</p>
          : !item.success && <p className="limit-warning"><TriangleAlert size={14} />{t(cached ? 'limits.stale' : 'limits.unavailable')}</p>}
        {hasWindows ? <UsageMeters usage={item} t={t} language={language} />
          : item.success && <p className="limit-warning limit-warning--pending">{t('limits.noWindows')}</p>}
      </article>
    })}</div>}
  </section>
}
