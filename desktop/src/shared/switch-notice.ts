import type { SwitchStatus, SwitchChatDetail } from './contracts'
import type { Translator } from '../renderer/src/locales/i18n'
import type { NoticeContent } from '../renderer/src/Notifications'

export type SwitchResultKey = 'profiles.opened' | 'profiles.restarted' | 'profiles.switched'

export function chatResultRows(chats: SwitchChatDetail[], t: Translator) {
  const titles = new Map<string, number>()
  for (const chat of chats) titles.set(chat.title, (titles.get(chat.title) ?? 0) + 1)
  return chats.map(chat => ({
    id: chat.id,
    title: chat.title && titles.get(chat.title) === 1 ? chat.title : [chat.title, chat.id].filter(Boolean).join(' · '),
    detail: t(`notifications.chat_${chat.state === 'attempted' ? 'uncertain' : chat.state}`)
  }))
}

export function switchNotice(status: SwitchStatus, name: string, resultKey: SwitchResultKey, recovering: boolean, t: Translator): NoticeContent {
  const phase = status.phase
  if (phase === 'starting') return { message: t('notifications.starting', { name }), tone: 'working', pinned: true }
  if (phase === 'replaced') return { message: t('notifications.replaced', { name }), tone: 'info' }
  const switched = t(resultKey, { name })
  if (phase === 'waiting' || phase === 'checking' || phase === 'sending' || phase === 'rechecking') {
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
  if (phase !== 'complete' && phase !== 'incomplete' && phase !== 'observing') throw Error('Unknown switch phase')
  const warning = status.warning === 'draftsUnavailable' ? 'v4.draftsUnavailable' : status.warning === 'captureUnavailable' ? 'profiles.captureUnavailable'
    : phase === 'incomplete' || status.warning === 'continuationIncomplete' ? 'profiles.continuationIncomplete' : null
  const chats = status.chats ?? undefined
  const detail = (warning === 'v4.draftsUnavailable' && status.draftsUnverified) ||
    (chats?.length && (!warning || warning === 'profiles.continuationIncomplete')) ? null
    : warning || (recovering ? 'notifications.resumed' : null)
  const sent = chats ? chats.filter(chat => chat.state === 'sent').length : status.sent
  const resumed = chats ? chats.filter(chat => chat.state === 'alreadyStarted').length : status.resumed
  const unconfirmed = chats ? chats.length - (sent ?? 0) - (resumed ?? 0) : status.unconfirmed
  const counts = [
    drafts,
    sent != null && t('notifications.sent', { count: sent }),
    resumed != null && t('notifications.resumedCount', { count: resumed }),
    unconfirmed != null && unconfirmed > 0 && t('notifications.unconfirmed', { count: unconfirmed })
  ].filter(Boolean).join(' · ')
  return { message: [switched, phase === 'observing' ? t('notifications.rechecking') : detail && t(detail), counts].filter(Boolean).join(' '),
    tone: warning || (unconfirmed ?? 0) > 0 ? 'warning' : 'success', chats, ...(phase === 'observing' ? { pinned: true } : {}) }
}
