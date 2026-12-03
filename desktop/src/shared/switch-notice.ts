import type { SwitchStatus } from './contracts'
import type { Translator } from '../renderer/src/locales/i18n'
import type { NoticeContent } from '../renderer/src/Notifications'

export type SwitchResultKey = 'profiles.opened' | 'profiles.restarted' | 'profiles.switched'

export function switchNotice(status: SwitchStatus, name: string, resultKey: SwitchResultKey, recovering: boolean, t: Translator): NoticeContent {
  const phase = status.phase
  if (phase === 'starting') return { message: t('notifications.starting', { name }), tone: 'working', pinned: true }
  if (phase === 'replaced') return { message: t('notifications.replaced', { name }), tone: 'info' }
  const switched = t(resultKey, { name })
  if (phase === 'waiting' || phase === 'checking' || phase === 'sending') {
    return {
      message: switched + ' ' + t(`notifications.${phase}`), tone: 'working', pinned: true,
      countdown: phase === 'waiting' && status.deadline != null ? { deadline: status.deadline, durationMs: status.durationMs } : undefined
    }
  }
  const drafts = [
    status.availableDrafts && t('v4.draftsAvailable', { count: status.availableDrafts }),
    status.restoredDrafts && t('v4.draftsRestored', { count: status.restoredDrafts }),
    status.draftsUnverified && t('v4.draftsUnavailable')
  ].filter(Boolean).join(' · ')
  if (phase === 'failed') {
    const message = status.warning === 'separateWindow' ? t('notifications.separateWindow') :
      [t('notifications.failed', { name }), status.message].filter(Boolean).join(' ')
    return { message: [message, drafts].filter(Boolean).join(' '), tone: 'error' }
  }
  if (phase !== 'complete' && phase !== 'incomplete') throw Error('Unknown switch phase')
  const warning = status.warning === 'draftsUnavailable' ? 'v4.draftsUnavailable' : status.warning === 'captureUnavailable' ? 'profiles.captureUnavailable'
    : phase === 'incomplete' || status.warning === 'continuationIncomplete' ? 'profiles.continuationIncomplete' : null
  const detail = warning === 'v4.draftsUnavailable' && status.draftsUnverified ? null
    : warning || (recovering ? 'notifications.resumed' : null)
  const counts = [
    drafts,
    status.sent != null && t('notifications.sent', { count: status.sent }),
    status.resumed != null && t('notifications.resumedCount', { count: status.resumed }),
    status.unconfirmed != null && status.unconfirmed > 0 && t('notifications.unconfirmed', { count: status.unconfirmed })
  ].filter(Boolean).join(' · ')
  return { message: [switched, detail && t(detail), counts].filter(Boolean).join(' '), tone: warning || (status.unconfirmed ?? 0) > 0 ? 'warning' : 'success' }
}
