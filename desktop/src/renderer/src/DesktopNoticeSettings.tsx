import { useEffect, useState } from 'react'
import { defaultNoticePreferences, noticeKinds } from '../../shared/desktop-notices'
import type { Translator } from './locales/i18n'
import { SettingGroup, SettingRow } from './ui'
export function DesktopNoticeSettings({ t }: { t: Translator }) {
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
    </SettingGroup>
  )
}
