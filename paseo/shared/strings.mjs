import en from './en.json' with { type: 'json' }
import ru from './ru.json' with { type: 'json' }
import zh from './zh.json' with { type: 'json' }

export const messages = { en, ru, zh }
export function strings(locale) {
  return messages[locale?.toLowerCase().split(/[-_]/)[0]] ?? en
}

export function remaining(profile, t) {
  return ['fiveHour', 'weekly', 'monthly']
    .flatMap((key) => {
      const window = profile[key]
      if (window?.percentLeft == null) return []
      const time = window.resetAt && new Date(window.resetAt)
      return [
        t[key] + ' ' + window.percentLeft + '%' + (time && Number.isFinite(+time) ? ' ↻ ' + time.toLocaleString() : '')
      ]
    })
    .join(' · ')
}

export function explain(error, t) {
  const key = error instanceof Error ? error.message : ''
  return ['unavailable', 'denied', 'quota', 'busy', 'blocked', 'changed', 'offline', 'file', 'save', 'mic'].includes(
    key
  )
    ? t[key]
    : t.rejected
}
