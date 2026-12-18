import { test } from 'node:test'
import assert from 'node:assert/strict'
import { mkdtemp, readdir, readFile, rm } from 'node:fs/promises'
import path from 'node:path'
import { tmpdir } from 'node:os'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { execFileSync } from 'node:child_process'
import { messages, strings } from '../shared/strings.mjs'

test('all supported locales have the same labels and messages', () => {
  for (const locale of ['ru', 'zh', 'en']) {
    assert.deepEqual(Object.keys(messages[locale]).sort(), Object.keys(messages.en).sort())
    for (const value of Object.values(messages[locale])) assert.ok(value.trim())
    assert.equal(strings(locale + '-XX'), messages[locale])
  }
})

test('release packages contain isolated sources, shared code and matching versions', async (t) => {
  const root = await mkdtemp(path.join(tmpdir(), 'svichka-dist-'))
  t.after(() => rm(root, { recursive: true, force: true }))
  const script = fileURLToPath(new URL('../../pi/package.mjs', import.meta.url))
  const build = () => execFileSync(process.execPath, [script, root], { stdio: 'pipe' })
  build()
  build()
  const version = JSON.parse(await readFile(new URL('../../desktop/package.json', import.meta.url), 'utf8')).version
  for (const folder of ['pi', 'paseo']) {
    const dir = path.join(root, folder)
    const pkg = JSON.parse(await readFile(path.join(dir, 'package.json'), 'utf8'))
    assert.equal(pkg.version, version)
    assert.equal(pkg.license, 'MIT')
    assert.ok((await readFile(path.join(dir, 'LICENSE'), 'utf8')).includes('MIT License'))
    assert.doesNotMatch(
      (await readdir(dir, { recursive: true })).join(' '),
      /node_modules|tests|auth\.json|\.env|\.log|AGENTS/
    )
    assert.equal(typeof (await import(pathToFileURL(path.join(dir, 'server', 'studio.mjs')))).createStudio, 'function')
  }
  assert.equal(typeof (await import(pathToFileURL(path.join(root, 'pi', 'extension.mjs')))).install, 'function')
})
