let selected: string | undefined
export function setAppTimeZone(value?: string) {
  if (!value || value === 'system') { selected = undefined; return }
  if (selected === value) return
  try { selected = new Intl.DateTimeFormat('en', { timeZone: value }).resolvedOptions().timeZone }
  catch { selected = undefined }
}
export const appTimeZone = () => selected
export const timeZones = () => ['system', 'UTC', ...Intl.supportedValuesOf('timeZone').filter(zone => zone !== 'UTC')]

export function resetClock(scheduledUtc: string, now: number) {
  const dateOnly = scheduledUtc.length === 10
  const startsAt = Date.parse(dateOnly ? scheduledUtc + 'T00:00:00Z' : scheduledUtc)
  const seconds = Math.max(0, Math.ceil((startsAt - now) / 1000))
  const duringDate = dateOnly && now >= startsAt && now < startsAt + 86_400_000
  return { dateOnly, seconds, duringDate }
}

