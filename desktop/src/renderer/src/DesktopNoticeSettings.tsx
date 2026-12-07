import { useEffect, useState } from 'react'
import { defaultNoticePreferences, noticeKinds } from '../../shared/desktop-notices'
import type { Translator } from './locales/i18n'
import { SettingGroup, SettingRow } from './ui'
export function DesktopNoticeSettings({ t, seconds, saveSeconds }: {
  t: Translator; seconds: number; saveSeconds: (value: number) => Promise<void>
}) {
  const [duration, setDuration] = useState(String(seconds))
  const valid = /^\d{1,3}$/.test(duration) && Number(duration) >= 1 && Number(duration) <= 600
  useEffect(() => setDuration(String(seconds)), [seconds])
  const [values, set] = useState(defaultNoticePreferences)
  const [busy, lock] = useState(true)
  const [failed, fail] = useState(false)
  const api = window.codexSwitcher.desktopNotices
  useEffect(() => {
    void api
      ?.get()
      .then(set)
      .catch(() => fail(true))
      .finally(() => lock(false))
  }, [api])
  return (
    <><SettingGroup title={t('notifications.title')}>
      <SettingRow title={t('notifications.duration')} description={t('notifications.durationHelp')}>
        <input type="number" min={1} max={600} step={1} aria-label={t('notifications.duration')}
          value={duration} onChange={event => setDuration(event.target.value)} />
        <button className="button" disabled={!valid || Number(duration) === seconds}
          onClick={() => void saveSeconds(Number(duration))}>{t('common.save')}</button>
      </SettingRow>
    </SettingGroup>
    <SettingGroup title={t('v4.desktopNotifications')}>
      {noticeKinds.map((k) => (
        <SettingRow key={k} title={t(`v4.${k}`)}>
          <button
            role="switch"
            aria-label={t(`v4.${k}`)}
            aria-checked={values[k]}
            className="toggle-switch"
            disabled={busy}
            onClick={async () => {
              if (!api) return
              lock(true)
              try {
                set(await api.set(k, !values[k]))
                fail(false)
              } catch {
                fail(true)
              } finally {
                lock(false)
              }
            }}
          >
            <span />
          </button>
        </SettingRow>
      ))}
      {failed && <p role="alert">{t('common.operationFailed')}</p>}
    </SettingGroup></>
  )
}
