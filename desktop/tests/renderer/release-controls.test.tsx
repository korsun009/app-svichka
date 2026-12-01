import { act, render, screen } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import type { UpdateState } from '../../src/shared/contracts'
import { useNotifications } from '../../src/renderer/src/Notifications'
import { createTranslator } from '../../src/renderer/src/locales/i18n'
import { UpdateSettingsRow, useReleaseControls } from '../../src/renderer/src/release-controls'

const t = createTranslator('en')

function Fixture() {
  const release = useReleaseControls(useNotifications(), t)
  return <UpdateSettingsRow t={t} disabled={false} release={release} />
}

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

it('clears a temporary connection error when update status is available again', async () => {
  vi.useFakeTimers()
  const current: UpdateState = {
    phase: 'up-to-date', currentVersion: '3.1.2', supported: true,
    availableVersion: null, releaseDate: null, downloadPercent: null, announcement: null
  }
  const get = vi.fn().mockRejectedValueOnce(new Error('Disconnected')).mockResolvedValue(current)
  vi.stubGlobal('codexSwitcher', { updates: { get } })
  await act(async () => { render(<Fixture />) })
  expect(screen.getByText(t('settings.updateError'))).toBeVisible()

  await act(() => vi.advanceTimersByTimeAsync(1_500))
  expect(screen.queryByText(t('settings.updateError'))).toBeNull()
  expect(screen.getByText(t('settings.updateCurrent', { version: current.currentVersion }))).toBeVisible()
})
