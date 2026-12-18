import { test } from 'node:test'
import assert from 'node:assert/strict'
import { mkdtemp, mkdir, writeFile, readFile, symlink, rm } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { createStudio, loadConfig, attachTools, kinds } from '../server/studio.mjs'

const png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIW2P4//8/AwAI/AL+KDvX6QAAAABJRU5ErkJggg=='
async function harness(t) {
  const root = await mkdtemp(path.join(tmpdir(), 'svichka-tools-'))
  t.after(() => rm(root, { recursive: true, force: true }))
  const cwd = path.join(root, 'chat')
  await mkdir(cwd)
  const config = { tools: true, key: 'test-only', port: 8766 }
  const state = {
    profiles: ['a', 'b'].map((name) => ({
      name,
      displayName: name.toUpperCase(),
      ready: true,
      search: true,
      image: true,
      audio: true,
      model: 'gpt-image-2.5-flare',
      token: 'redact',
      chatModels: ['gpt-5.4']
    })),
    selection: { search: 'a', audio: 'b', image: 'b' },
    models: ['gpt-image-2.5-flare'],
    auth: 'redact'
  }
  const calls = []
  const studio = createStudio(
    async () => config,
    async (url, init) => {
      assert.equal(init.redirect, 'error')
      assert.equal(init.headers.Authorization, 'Bearer test-only')
      assert.match(url, /^http:\/\/127\.0\.0\.1:8766\/v1\//)
      const route = url.split('/v1/')[1]
      calls.push({ route, body: init.body && JSON.parse(init.body) })
      const output =
        route === 'studio'
          ? state
          : route === 'limits'
            ? [{ name: 'a', fiveHour: { percentLeft: 23, resetAt: '2026-03-08T10:00:00Z' }, error: 'redact' }]
            : {
                text: 'answer https://example.com',
                image: calls.at(-1).body?.kind === 'image' ? png : undefined,
                auth: 'redact'
              }
      return Response.json(output)
    }
  )
  return { state, config, calls, studio, cwd, root }
}

test('defaults to read-only, scoped loopback and no credentials in snapshots', async (t) => {
  const { studio, calls, config } = await harness(t)
  const env = { SVICHKA_PI_KEY: 'synthetic', SVICHKA_PI_TOOLS: 'true', SVICHKA_PASEO_CHAT: '1' }
  assert.equal((await loadConfig('pi', env)).tools, false)
  const view = await studio.view()
  assert.equal(view.profiles[0].fiveHour.percentLeft, 23)
  assert.doesNotMatch(JSON.stringify(view), /test-only|redact/)
  await assert.rejects(studio.open(), /denied/)
  await assert.rejects(studio.configure({ selection: view.selection }), /denied/)
  assert.equal(calls.length, 2)
  config.tools = false
  await assert.rejects(studio.run('search', { prompt: 'hi' }), /denied/)
  config.open = true
  await studio.open()
  assert.deepEqual(calls.at(-1), { route: 'studio/open', body: {} })
  config.configure = true
  await studio.configure({ selection: view.selection })
  assert.deepEqual(calls.at(-1), { route: 'studio/configure', body: { selection: view.selection } })
})

test('tool selection is independent of chat and revalidated every time, without retries', async (t) => {
  const { studio, state, calls } = await harness(t)
  const result = await studio.run('search', { name: 'b', prompt: 'question', model: 'other' })
  assert.equal(result.text, 'answer https://example.com')
  assert.deepEqual(calls.at(-1).body, { kind: 'search', name: 'a', prompt: 'question' })
  state.profiles[0].search = false
  await assert.rejects(studio.run('search', { prompt: 'question' }), /unavailable/)
  state.profiles[0].search = true
  state.selection.search = 'b'
  await assert.rejects(studio.run('search', { prompt: 'question', expected: 'a' }), /changed/)
  state.selection.search = ''
  await assert.rejects(studio.run('search', { prompt: 'question' }), /unavailable/)
  state.profiles[1].model = 'cx/gpt-image-2.5-flare'
  await assert.rejects(studio.run('image', { prompt: 'question' }), /unavailable/)
  assert.equal(calls.filter((c) => c.route === 'studio/run').length, 1)
})

test('create, edit and read audio inside the workspace with the exact selected model', async (t) => {
  const { studio, calls, cwd } = await harness(t)
  const result = await studio.run('image', { prompt: 'draw' }, cwd)
  assert.equal(calls.at(-1).body.name, 'b')
  assert.equal(calls.at(-1).body.model, 'gpt-image-2.5-flare')
  assert.equal(await readFile(path.join(cwd, result.file), 'base64'), png)
  const edit = await studio.run('image', { prompt: 'edit', file: result.file }, cwd)
  assert.notEqual(result.file, edit.file)
  assert.equal(calls.at(-1).body.file, png)
  assert.equal(calls.at(-1).body.mime, 'image/png')
  await writeFile(path.join(cwd, 'voice.wav'), 'RIFF1234WAVEdata')
  await studio.run('audio', { file: 'voice.wav' }, cwd)
  assert.equal(calls.at(-1).body.mime, 'audio/wav')
  assert.equal(calls.at(-1).body.name, 'b')
})

test('rejects path escapes, links, disguised credentials and oversized files before upload', async (t) => {
  const { studio, calls, cwd, root } = await harness(t)
  await writeFile(path.join(root, 'x.png'), Buffer.from(png, 'base64'))
  await symlink(root, path.join(cwd, 'escape'), 'junction')
  await writeFile(path.join(cwd, 'fake.png'), '{"secret":"not an image"}')
  await writeFile(path.join(cwd, 'large.png'), Buffer.alloc(8388609))
  for (const file of [
    '../x.png',
    '..\\x.png',
    '/x.png',
    'C:\\x.png',
    'escape/x.png',
    'x:other.png',
    'fake.png',
    'large.png',
    'auth.json'
  ]) {
    await assert.rejects(studio.run('image', { prompt: 'p', file }, cwd), /file/)
  }
  assert.equal(calls.filter((c) => c.route === 'studio/run').length, 0)
})

test('Paseo attaches to the opening worker only, honors capability and policy, suppresses duplicate Pi tools', () => {
  const tools = kinds.map((k) => ({ name: 'svichka_' + k }))
  const request = {
    agentId: 'codex-worker',
    provider: 'codex',
    purpose: 'interactive',
    env: { HOME: 'kept' },
    capabilities: { tools: true, disabledTools: ['svichka_audio'] },
    tools: [tools[0]],
    metadata: { keep: true }
  }
  const opened = attachTools(request, tools)
  assert.equal(opened.agentId, request.agentId)
  assert.equal(opened.provider, 'codex')
  assert.deepEqual(opened.env, request.env)
  assert.deepEqual(opened.tools, [tools[0], tools[1]])
  assert.equal(attachTools({ ...request, purpose: 'history' }, tools), undefined)
  assert.equal(attachTools({ ...request, capabilities: { tools: false } }, tools), undefined)
  assert.equal(attachTools({ ...request, provider: 'pi' }, tools).env.SVICHKA_ATTACHED_BY_PASEO, '1')
})

test('errors and redirects cannot return API details or try a second endpoint', async () => {
  let calls = 0
  const studio = createStudio(
    async () => ({ key: 'fake', port: 8766 }),
    async () => {
      calls++
      return new Response('private upstream content', { status: 403 })
    }
  )
  await assert.rejects(studio.catalog(), { message: 'denied' })
  assert.equal(calls, 1)
})

test('timeline previews only read generated image names and recheck permissions', async (t) => {
  const { studio, config, cwd } = await harness(t)
  const { file } = await studio.run('image', { prompt: 'test' }, cwd)
  assert.equal(await studio.preview(cwd, file), png)
  await assert.rejects(studio.preview(cwd, 'outside.png'), /file/)
  config.tools = false
  await assert.rejects(studio.preview(cwd, file), /denied/)
})

test('only explicit WebM dictation is accepted and quota failure never retries a request', async (t) => {
  const { studio, calls } = await harness(t)
  await assert.rejects(studio.run('audio', { recording: png }), /file/)
  await studio.run('audio', { recording: Buffer.from('1a45dfa3', 'hex').toString('base64') })
  assert.equal(calls.at(-1).body.mime, 'audio/webm')
  const limited = createStudio(
    async () => ({ port: 8766, key: 'fake' }),
    async () => new Response('', { status: 429 })
  )
  await assert.rejects(limited.catalog(), /quota/)
})
