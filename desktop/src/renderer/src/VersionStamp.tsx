import { createContext, useContext } from 'react'
import { version } from '../../../package.json'
import { APP_NAME } from '../../shared/branding'
import { createTranslator, type Language } from './locales/i18n'
import artwork from './assets/svichka-version.svg'

export const LanguageContext = createContext<Language>('ru')

export function VersionStamp() {
  const language = useContext(LanguageContext)
  const label = createTranslator(language)('common.version', { version })
  return <div className="version-stamp" role="img" aria-label={APP_NAME + ' · ' + label}>
    <img src={artwork} alt="" draggable={false} />
    <svg viewBox="0 0 1254 1254" aria-hidden="true">
      <text x="678" y="1014" transform="rotate(-12.7 678 1014)" textAnchor="middle"
        textLength="787" lengthAdjust="spacingAndGlyphs">{label}</text>
    </svg>
  </div>
}
