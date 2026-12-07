import { appTimeZone } from '../time-zone'
import { APP_NAME } from '../../../shared/branding'
import ru from './ru.json'
import en from './en.json'
import zh from './zh.json'

export const translations = { ru, en, zh }

export type Language = keyof typeof translations

type Join<Prefix extends string, Key extends string> = Prefix extends '' ? Key : `${Prefix}.${Key}`
type LeafKeys<Value, Prefix extends string = ''> = Value extends string
  ? Prefix
  : { [Key in keyof Value & string]: LeafKeys<Value[Key], Join<Prefix, Key>> }[keyof Value & string]

export type TranslationKey = LeafKeys<(typeof translations)['ru']>
export type TranslationVariables = Record<string, string | number>
export type Translator = (key: TranslationKey, variables?: TranslationVariables) => string

export const localeByLanguage: Record<Language, string> = {
  ru: 'ru-RU',
  en: 'en-US',
  zh: 'zh-CN'
}

export function resolveLanguage(locale: string): Language {
  const code = locale.toLowerCase().split(/[-_]/)[0]
  return code === 'ru' || code === 'zh' ? code : 'en'
}

function readTranslation(language: Language, key: TranslationKey): string {
  if (key.startsWith('legacy.')) {
    const name = key.slice(7) as keyof typeof ru.legacy
    return Object.hasOwn(translations[language].legacy, name) ? translations[language].legacy[name] : key
  }
  const parts = key.split('.')
  let value: unknown = translations[language]
  for (const part of parts) {
    if (!value || typeof value !== 'object' || !Object.hasOwn(value, part)) {
      value = undefined
      break
    }
    value = (value as Record<string, unknown>)[part]
  }

  if (typeof value === 'string') return value
  if (language !== 'ru') return readTranslation('ru', key)
  return key
}

export function createTranslator(language: Language): Translator {
  return (key, variables = {}) => {
    const template = readTranslation(language, key)
    return template.replace(/\{\{(\w+)\}\}/g, (match, variable: string) => {
      if (variable === 'appName') return APP_NAME
      return Object.hasOwn(variables, variable) ? String(variables[variable]) : match
    })
  }
}

// Backend validation codes share the same keys as the controls that raised them.
export function translateServiceMessage(message: string, t: Translator): string {
  return /^[a-z][A-Za-z0-9]*(\.[A-Za-z0-9]+)+$/.test(message) ? t(message as TranslationKey) : message
}

export function formatDateTime(value: string, language: Language): string {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  return new Intl.DateTimeFormat(localeByLanguage[language], {
    timeZone: appTimeZone(),
    dateStyle: 'medium',
    timeStyle: 'short'
  }).format(date)
}
