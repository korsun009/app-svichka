import { useEffect } from 'react'
import type { ResetBoard } from '../../shared/reset-announcements'
import type { Language, Translator } from './locales/i18n'
import type { NoticeContent } from './Notifications'

export function useResetNotices(
  ready: boolean,
  language: Language,
  t: Translator,
  put: (id: string, n: NoticeContent) => void,
  dismiss: (id: string) => void,
  open: (id: string) => void
) {
  useEffect(() => {
    if (!ready) return
    let alive = true,
      reading = false
    const displayed = new Set<string>()
    async function refresh() {
      if (reading) return
      reading = true
      try {
        const data = (await window.codexSwitcher.invoke<ResetBoard>('getResetAnnouncements')).data
        if (!alive || !Array.isArray(data?.current)) return
        const current = new Set<string>()
        for (const { announcement: a } of data.current) {
          const id = 'reset:' + a.id
          current.add(id)
          if (displayed.has(id) || localStorage.getItem(id) === 'seen') continue
          displayed.add(id)
          const seen = () => {
            localStorage.setItem(id, 'seen')
            dismiss(id)
          }
          put(id, {
            tone: 'info',
            pinned: true,
            message: [t('v4.newReset'), (a.messages[language] ?? a.messages.en ?? []).map((s) => s.text).join('')].join(
              ' · '
            ),
            action: {
              label: t('v4.open'),
              run: async () => {
                try {
                  const result = await window.codexSwitcher.invoke<ResetBoard>('getResetAnnouncements')
                  if (!alive || !result.ok || !Array.isArray(result.data?.current)) return
                  if (result.data.current.some(row => row.announcement.id === a.id)) {
                    seen()
                    open(a.id)
                  } else {
                    displayed.delete(id)
                    dismiss(id)
                  }
                } catch {
                  /* Keep the action available when the worker is temporarily offline. */
                }
              }
            },
            onDismiss: seen
          })
        }
        for (const id of displayed)
          if (!current.has(id)) {
            dismiss(id)
            displayed.delete(id)
          }
      } catch {
        /* Retry when the worker is available. */
      } finally {
        reading = false
      }
    }
    void refresh()
    const timer = setInterval(() => void refresh(), 30000)
    return () => {
      alive = false
      clearInterval(timer)
      for (const id of displayed) dismiss(id)
    }
  }, [ready, language, t, put, dismiss, open])
}
