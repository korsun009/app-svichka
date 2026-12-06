import { render, screen } from '@testing-library/react'
import { afterEach, expect, it } from 'vitest'
import type { ProfileLimits } from '../../src/shared/contracts'
import { UsageMeters, exhausted } from '../../src/renderer/src/UsageMeters'
import { createTranslator } from '../../src/renderer/src/locales/i18n'
import { setAppTimeZone } from '../../src/renderer/src/time-zone'

const usage: ProfileLimits = { name: 'free', displayName: 'Free', success: true, fiveHour: null, weekly: null,
  error: null, fetchedAt: null, monthly: { percentLeft: 0, resetAt: '2027-01-05T21:11:00Z' } }

afterEach(() => setAppTimeZone('system'))

it('shows monthly exhaustion and formats the server reset in the selected timezone', () => {
  setAppTimeZone('Asia/Tokyo')
  render(<UsageMeters usage={usage} t={createTranslator('ru')} language="ru" />)
  expect(exhausted(usage)).toBe(true)
  expect(screen.getByRole('progressbar', { name: /Ежемесячно/ })).toHaveAttribute('aria-valuenow', '0')
  expect(screen.getByText('0%')).toHaveAttribute('data-band', 'red')
  expect(screen.getByText(/06:11/)).toBeVisible()
})

it('identifies an unrecognized duration without assigning it to a known meter', () => {
  render(<UsageMeters usage={{ ...usage, monthly: null, hasUnrecognizedWindows: true }} t={createTranslator('en')} language="en" />)
  expect(screen.getByText('Codex returned a window with an unrecognized duration.')).toBeVisible()
  expect(screen.queryByRole('progressbar')).toBeNull()
})
