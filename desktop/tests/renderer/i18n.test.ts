import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import { createTranslator, formatDateTime, localeByLanguage, type TranslationKey } from '../../src/renderer/src/locales/i18n'

const translationsPath = resolve(process.cwd(), 'src/renderer/src/locales/translations.json')

function flattenKeys(value: unknown, prefix = ''): string[] {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return [prefix]
  return Object.entries(value).flatMap(([key, child]) => flattenKeys(child, prefix ? `${prefix}.${key}` : key))
}

describe('renderer translations', () => {
  it('keeps RU, EN and ZH in one JSON file with identical keys', () => {
    const translations = JSON.parse(readFileSync(translationsPath, 'utf8')) as Record<string, unknown>
    expect(Object.keys(translations)).toEqual(['ru', 'en', 'zh'])

    const russianKeys = flattenKeys(translations.ru).sort()
    expect(russianKeys.length).toBeGreaterThan(70)
    expect(flattenKeys(translations.en).sort()).toEqual(russianKeys)
    expect(flattenKeys(translations.zh).sort()).toEqual(russianKeys)
  })
})

it('keeps all message placeholders intact in every language', () => {
  const english = createTranslator('en')
  const chinese = createTranslator('zh')
  const russian = createTranslator('ru')
  const translations = JSON.parse(readFileSync(translationsPath, 'utf8')) as Record<string, unknown>
  const placeholders = (message: string) => [...message.matchAll(/\{\{(\w+)\}\}/g)].map(([, name]) => name).sort()
  for (const key of flattenKeys(translations.ru) as TranslationKey[]) {
    const expected = placeholders(russian(key))
    expect(placeholders(english(key)), key).toEqual(expected)
    expect(placeholders(chinese(key)), key).toEqual(expected)
  }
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
