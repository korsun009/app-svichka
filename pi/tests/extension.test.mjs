import { test } from 'node:test'
import assert from 'node:assert/strict'
import { install, providerId } from '../extension.mjs'

const model = {
  id: 'gpt-5.4',
  name: 'GPT',
  api: 'openai-codex-responses',
  provider: 'openai-codex',
  baseUrl: 'https://example.test',
  reasoning: true,
  input: ['text', 'image'],
  contextWindow: 100,
  maxTokens: 40,
  headers: { unsafe: 'sensitive' }
}
async function harness(overrides = {}, env = {}) {
  const sessions = new Map(),
    providers = new Map(),
    tools = [],
    notices = []
  const profiles = ['a', 'b'].map((name) => ({ name, displayName: name, ready: true, chatModels: [model.id] }))
  const config = { chat: true, tools: true, key: 'sensitive', port: 8766, language: 'en' }
  const studio = {
    config: async () => config,
    catalog: async () => ({ profiles }),
    view: async () => ({ profiles }),
    run: async (kind, args, cwd) => ({ text: kind + ' ' + args.prompt + ' ' + cwd })
  }
  const ctx = {
    model,
    mode: 'tui',
    hasUI: true,
    cwd: 'chat-A',
    isIdle: () => true,
    hasPendingMessages: () => false,
    ui: { select: async (_, items) => items[1], confirm: async () => true, notify: (t) => notices.push(t) },
    modelRegistry: {
      find: (name, id) =>
        providers.get(name)?.models.find((m) => m.id === id) && {
          ...model,
          provider: name,
          baseUrl: providers.get(name).baseUrl
        }
    },
    ...overrides
  }
  const pi = {
    registerProvider: (n, p) => providers.set(n, p),
    registerTool: (t) => tools.push(t),
    registerCommand: (n, c) => sessions.set(n, c.handler),
    on: (n, h) => sessions.set(n, h),
    getThinkingLevel: () => 'medium',
    setModel: async (m) => {
      ctx.model = m
      return true
    }
  }
  await install(pi, studio, { models: [model], env, stream: (_model, _context, options) => options })
  return {
    ctx,
    pi,
    studio,
    profiles,
    providers,
    tools,
    config,
    notices,
    sessions,
    command: () => sessions.get('svichka')('', ctx)
  }
}

test('independent providers, model identity, A-B-A in one chat, no token in provider definitions', async () => {
  const a = await harness(),
    other = await harness()
  assert.equal(a.providers.size, 2)
  assert.doesNotMatch(JSON.stringify([...a.providers]), /sensitive|example.test/)
  for (const name of ['a', 'b', 'a']) {
    a.ctx.ui.select = async (_, options) => options[name === 'a' ? 0 : 1]
    await a.command()
    assert.equal(a.ctx.model.provider, providerId(name))
    assert.equal(a.ctx.model.id, model.id)
    assert.equal(other.ctx.model, model)
  }
  assert.equal(a.providers.get(providerId('a')).baseUrl, 'http://127.0.0.1:8766/v1/pi/a')
})

test('busy, queue, unsupported model, cancellation, lost permission and expired profile refuse a change', async () => {
  for (const change of [
    (a) => (a.ctx.isIdle = () => false),
    (a) => (a.ctx.hasPendingMessages = () => true),
    (a) => (a.ctx.modelRegistry.find = () => undefined),
    (a) => (a.ctx.ui.confirm = async () => false),
    (a) => (a.config.chat = false),
    (a) => (a.profiles[1].ready = false),
    (a) =>
      (a.ctx.ui.confirm = async () => {
        a.ctx.hasPendingMessages = () => true
        return true
      })
  ]) {
    const a = await harness()
    change(a)
    await a.command()
    assert.equal(a.ctx.model, model)
  }
})

test('unconfirmed changes roll back and failed rollback blocks the next input', async () => {
  const a = await harness()
  a.pi.setModel = async (m) => {
    a.ctx.model = m === model ? m : { ...m, id: 'wrong' }
    return true
  }
  await a.command()
  assert.equal(a.ctx.model, model)
  a.pi.setModel = async (m) => {
    a.ctx.model = { ...m, id: 'wrong' }
    return true
  }
  await a.command()
  assert.equal((await a.sessions.get('input')({}, a.ctx)).action, 'handled')
})

test('explicit Pi tools work with a non-OpenAI chat and return only the result', async () => {
  const a = await harness({ model: { id: 'local', provider: 'other' } })
  const tool = a.tools.find((t) => t.name === 'svichka_search')
  const result = await tool.execute('id', { prompt: 'test' }, undefined, undefined, a.ctx)
  assert.equal(result.content[0].text, 'search test chat-A')
  assert.equal(a.ctx.model.provider, 'other')
})

test('only a worker with attached tools suppresses native Pi registrations', async () => {
  assert.equal((await harness({}, { SVICHKA_PASEO_TOOLS: '1' })).tools.length, 3)
  assert.equal((await harness({}, { SVICHKA_ATTACHED_BY_PASEO: '1' })).tools.length, 0)
})

test('provider checks permission again before every stream and only sends a key to its fixed URL', async (t) => {
  const a = await harness()
  const provider = a.providers.get(providerId('b'))
  const options = provider.streamSimple(model, {}, { maxRetries: 5 })
  const sent = []
  t.mock.method(globalThis, 'fetch', async (url, init) => {
    sent.push({ url, init })
    return new Response()
  })
  assert.equal(options.maxRetries, 0)
  const url = provider.baseUrl + '/responses'
  await options.fetch(url, { method: 'POST' })
  assert.equal(sent[0].init.headers.get('authorization'), 'Bearer sensitive')
  assert.equal(sent[0].init.redirect, 'error')
  await assert.rejects(options.fetch('https://example.test', { method: 'POST' }))
  await assert.rejects(options.fetch(url.replace('/b/', '/a/'), { method: 'POST' }))
  a.config.chat = false
  await assert.rejects(options.fetch(url, { method: 'POST' }))
  assert.equal(sent.length, 1)
})
