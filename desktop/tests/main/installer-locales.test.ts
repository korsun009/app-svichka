import { createRequire } from 'node:module'
import { expect, it } from 'vitest'

const { nsisLiteral } = createRequire(import.meta.url)('../../build/installer-locales.cjs')

it('preserves translated punctuation and multiline text as a single NSIS string', () => {
  expect(nsisLiteral('«$100»\n"OK"')).toBe('«$$100»$\\r$\\n$\\"OK$\\"')
})
