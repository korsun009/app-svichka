import { describe, expect, it } from 'vitest'
import { createTranslator, formatDateTime, localeByLanguage, translations, translateServiceMessage } from '../../src/renderer/src/locales/i18n'

function entries(value: Record<string, unknown>, prefix = ''): [string, string][] {
  return Object.entries(value).flatMap(([key, child]) => {
    const path = prefix + key
    return typeof child === 'string' ? [[path, child] as [string, string]] : entries(child as Record<string, unknown>, path + '.')
  })
}

describe('renderer translations', () => {
  const russian = new Map(entries(translations.ru))
  const placeholders = (message: string) => [...message.matchAll(/\{\{(\w+)\}\}|\{(\d+)\}/g)].map(([, name, index]) => name ?? index).sort()
  it('ships a separate catalog for each supported language', () => {
    expect(Object.keys(translations)).toEqual(['ru', 'en', 'zh'])
    expect(russian.size).toBeGreaterThan(70)
  })

  it.each(Object.keys(translations) as (keyof typeof translations)[])('preserves every key and raw placeholder in %s', language => {
    const localized = new Map(entries(translations[language]))
    expect([...localized.keys()].sort()).toEqual([...russian.keys()].sort())
    for (const [key, reference] of russian) {
      expect(placeholders(localized.get(key)!), key).toEqual(placeholders(reference))
    }
  })
})

it('interpolates zero counts and preserves literal profile names', () => {
  const profile = 'Fixture {{count}} <example>'
  const t = createTranslator('en')
  expect(t('notifications.sent', { count: 0 })).toBe('Commands acknowledged: 0')
  expect(t('notifications.starting', { name: profile })).toBe('Starting Codex with “Fixture {{count}} <example>”…')
})

it.each(['ru', 'en', 'zh'] as const)('formats valid timestamps for %s with the host time zone', language => {
  const timestamp = '2026-08-07T12:30:00Z'
  expect(formatDateTime(timestamp, language)).toBe(
    new Intl.DateTimeFormat(localeByLanguage[language], { dateStyle: 'medium', timeStyle: 'short' }).format(new Date(timestamp))
  )
  expect(formatDateTime('unrecognized date', language)).toBe('unrecognized date')
})

it('translates backend validation codes and preserves diagnostic details supplied as text', () => {
  const t = createTranslator('en')
  expect(translateServiceMessage('api.invalidPort', t)).toBe(t('api.invalidPort'))
  expect(translateServiceMessage('Diagnostics from a file.', t)).toBe('Diagnostics from a file.')
})
