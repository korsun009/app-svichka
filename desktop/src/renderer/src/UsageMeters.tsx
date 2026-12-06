import { Clock3 } from 'lucide-react'
import type { LimitWindow, ProfileLimits } from '../../shared/contracts'
import { formatDateTime, localeByLanguage, type Language, type Translator } from './locales/i18n'

export const exhausted = (usage?: ProfileLimits) => usage?.fiveHour?.percentLeft === 0 || usage?.weekly?.percentLeft === 0 || usage?.monthly?.percentLeft === 0
export const limitBand = (remaining: number) => remaining >= 40 ? 'green' : remaining >= 10 ? 'yellow' : 'red'

type Appearance = { t: Translator; language: Language; compact?: boolean }

export function UsageMeters({ usage, ...appearance }: Appearance & { usage: ProfileLimits }) {
  return <div className="limit-card__windows">
    {usage.fiveHour && <LimitMeter title={appearance.t('limits.fiveHour')} window={usage.fiveHour} {...appearance} />}
    {usage.monthly && <LimitMeter title={appearance.t('limits.monthly')} window={usage.monthly} {...appearance} />}
    {usage.hasUnrecognizedWindows && <p className="limit-warning">{appearance.t('limits.unrecognizedWindow')}</p>}
    {usage.weekly && <LimitMeter title={appearance.t('limits.weekly')} window={usage.weekly} {...appearance} />}
  </div>
}

function LimitMeter({ title, window, t, language, compact }: Appearance & { title: string; window: LimitWindow }) {
  const percent = typeof window.percentLeft === 'number' && Number.isFinite(window.percentLeft)
    ? Math.min(100, Math.max(0, window.percentLeft)) : null
  const remaining = percent === null ? t('limits.remainingUnknown')
    : new Intl.NumberFormat(localeByLanguage[language], { maximumFractionDigits: 1 }).format(percent) + '%'

  return <div className={'limit-meter' + (compact ? ' limit-meter--compact' : '')}>
    <span className="limit-meter__label">{title}</span>
    {percent === null
      ? <span className="limit-meter__unknown" title={remaining}>{remaining}</span>
      : <>
        <strong className="limit-meter__value" data-band={limitBand(percent)}>{remaining}</strong>
        <div className="limit-meter__track" role="progressbar" aria-label={t('limits.progressLabel', { title, percent: remaining })}
          aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent}>
          <span data-band={limitBand(percent)} style={{ width: percent + '%' }} />
        </div>
      </>}
    {!compact && <div className="limit-meter__reset">
      <Clock3 size={14} />
      {window.resetAt ? <span>{t('limits.resetAt', { date: formatDateTime(window.resetAt, language) })}</span> : <span>{t('limits.resetUnknown')}</span>}
    </div>}
  </div>
}
