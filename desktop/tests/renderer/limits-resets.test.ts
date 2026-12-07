import { afterEach, describe, expect, it } from 'vitest'
import { exhausted, limitBand } from '../../src/renderer/src/UsageMeters'
import { formatDateTime } from '../../src/renderer/src/locales/i18n'
import { appTimeZone, resetClock, setAppTimeZone, timeZones } from '../../src/renderer/src/time-zone'
import type { ProfileLimits } from '../../src/shared/contracts'

describe('remaining quota', () => {
  it.each([[100, 'green'], [40, 'green'], [39.9, 'yellow'], [10, 'yellow'], [9.9, 'red'], [0, 'red']] as const)(
    'shows %s as %s', (percent, color) => expect(limitBand(percent)).toBe(color))
  it('marks the entire card when either supported window is zero', () => {
    const usage: ProfileLimits = { name: 'a', displayName: 'a', success: true, fetchedAt: null, error: null, fiveHour: null, weekly: null }
    expect(exhausted(usage)).toBe(false)
    expect(exhausted({ ...usage, weekly: { percentLeft: 0, resetAt: null } })).toBe(true)
  })
})

describe('reset time', () => {
  afterEach(() => setAppTimeZone('system'))
  it('switches every formatted instant to the selected IANA timezone, including DST', () => {
    for (const zone of ['America/New_York', 'Asia/Tokyo']) {
      setAppTimeZone(zone)
      expect(timeZones()).toContain(zone)
      for (const stamp of ['2026-01-06T16:31:00Z', '2026-07-06T16:31:00Z']) {
        expect(formatDateTime(stamp, 'en')).toBe(new Intl.DateTimeFormat('en-US', {
          timeZone: zone, dateStyle: 'medium', timeStyle: 'short'
        }).format(new Date(stamp)))
      }
    }
    setAppTimeZone('system')
    expect(appTimeZone()).toBeUndefined()
  })
  it('counts exact instants and distinguishes being inside the entire UTC day', () => {
    setAppTimeZone('America/New_York')
    const now = Date.parse('2026-03-07T23:59:58.500Z')
    expect(resetClock('2026-03-08T00:00:00Z', now)).toEqual({ dateOnly: false, seconds: 2, duringDate: false })
    expect(resetClock('2026-03-08', now + 2000)).toEqual({ dateOnly: true, seconds: 0, duringDate: true })
    expect(resetClock('2026-03-08', now + 86_403_000).duringDate).toBe(false)
  })
})

