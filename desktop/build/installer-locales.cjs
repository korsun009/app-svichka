const fs = require('node:fs')
const path = require('node:path')

const languages = { en: 1033, ru: 1049, zh: 2052 }
const fields = {
  SvFirst: 'welcome',
  SvUpdate: 'upgrade',
  SvAbout: 'about',
  SvChanges: 'changes',
  SvOptions: 'shortcuts',
  SvDesktop: 'desktop',
  SvStart: 'startMenu'
}
function translations(language) {
  return require(path.join(__dirname, '../src/renderer/src/locales', language + '.json')).installer
}
function nsisLiteral(value) {
  return value.replace(/\$/g, () => '$$').replace(/"/g, () => '$\\"').replace(/\r\n|\r|\n/g, () => '$\\r$\\n')
}
function nsisStrings() {
  const lines = []
  for (const [language, id] of Object.entries(languages)) {
    for (const [name, key] of Object.entries(fields)) {
      const value = translations(language)[key]
      if (typeof value !== 'string' || !value) throw new Error('Missing installer translation ' + language + '.' + key)
      lines.push('LangString ' + name + ' ' + id + ' "' + nsisLiteral(value) + '"')
    }
  }
  return '\uFEFF' + lines.join('\r\n')
}
if (require.main === module) fs.writeFileSync(process.argv[2], nsisStrings(), 'utf8')
module.exports = { languages, nsisLiteral, nsisStrings, translations }
