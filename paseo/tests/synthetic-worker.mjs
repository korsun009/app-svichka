import { createInterface } from 'node:readline'
import { appendFileSync, existsSync, writeFileSync } from 'node:fs'
import { randomUUID } from 'node:crypto'
import { createServer } from 'node:http'
import { join } from 'node:path'
// The fixture is a stand-in for codex app-server. It never logs headers, URLs or request contents.
const home = process.env.PASEO_HOME
if (!home || !existsSync(join(home, 'synthetic-only'))) throw new Error('Use smoke-codex.ps1')
const png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIW2P4//8/AwAI/AL+KDvX6QAAAABJRU5ErkJggg=='
const log = (...args) =>
  appendFileSync(join(process.env.PASEO_HOME, 'stub-safe.log'), process.pid + ' ' + args.join(' ') + '\n')
const send = (event) => process.stdout.write(JSON.stringify(event) + '\n')
const notify = (method, params) => send({ method, params })
log('launch', process.argv.includes('app-server'))
if (process.argv.includes('--version')) {
  console.log('codex-cli 0.179.0')
  process.exit(0)
}
const threadId = randomUUID(),
  turnId = randomUUID()
const thread = {
  id: threadId,
  cwd: process.cwd(),
  turns: [],
  modelProvider: 'openai',
  status: { type: 'idle' },
  createdAt: 1700000000,
  updatedAt: 1700000000,
  source: 'cli',
  cliVersion: '0.179.0'
}
let api
async function probe(server) {
  const u = new URL(server.url)
  if (!['127.0.0.1', 'localhost', '[::1]'].includes(u.hostname)) throw Error('not fixture')
  let session = ''
  async function rpc(method, params, id) {
    const headers = {
      ...server.http_headers,
      accept: 'text/event-stream, application/json',
      'content-type': 'application/json'
    }
    if (session) headers['mcp-session-id'] = session
    const response = await fetch(u, {
      method: 'POST',
      headers,
      body: JSON.stringify({ jsonrpc: '2.0', id, method, params }),
      redirect: 'error',
      signal: AbortSignal.timeout(10000)
    })
    if (response.headers.get('mcp-session-id')) session = response.headers.get('mcp-session-id')
    const raw = await response.text()
    log(method, response.status)
    if (!raw) return {}
    const line = raw.split('\n').find((l) => l.startsWith('data:'))
    const data = JSON.parse(line ? line.slice(5).trim() : raw)
    if (data.error) log('error code', data.error.code)
    return data.result ?? {}
  }
  await rpc(
    'initialize',
    { protocolVersion: '2025-03-26', capabilities: {}, clientInfo: { name: 'synthetic-codex', version: '1' } },
    1
  )
  await rpc('notifications/initialized', {})
  const items = await rpc('tools/list', {}, 2)
  const names = (items.tools ?? []).map((t) => t.name).filter((n) => n.includes('svichka'))
  log('tools', JSON.stringify(names))
  const call = async (kind, args, id) => {
    const result = await rpc('tools/call', { name: 'svichka_' + kind, arguments: args }, id)
    if (result.isError) throw Error('tool error')
    return result.content?.[0]?.text
  }
  const search = await call('search', { prompt: 'synthetic search' }, 3)
  if (!search?.includes('synthetic source')) throw Error('search result')
  log('search-ok')
  const generated = await call('image', { prompt: 'generate' }, 4)
  const file = generated.match(/svichka-[a-f0-9-]+\.png/)?.[0]
  if (!file || !existsSync(join(process.cwd(), file))) throw Error('new image')
  log('generate-ok')
  const edit = await call('image', { prompt: 'edit', file }, 5)
  if (!edit?.includes('svichka-') || edit.includes(file)) throw Error('edit result')
  log('edit-ok')
  writeFileSync(join(process.cwd(), 'fixture.wav'), 'RIFF1234WAVEdata', { flag: 'wx' })
  const transcript = await call('audio', { file: 'fixture.wav' }, 6)
  if (transcript !== 'fixture text') throw Error('audio result')
  log('audio-ok')
}
for await (const line of createInterface({ input: process.stdin })) {
  const { id, method, params: p } = JSON.parse(line)
  log(method)
  if (id == null) continue
  let result = {}
  if (method === 'initialize')
    result = { userAgent: 'codex_cli_rs/0.179.0', platformFamily: 'windows', platformOs: 'windows' }
  if (method === 'model/list')
    result = {
      data: [
        {
          id: 'gpt-5.4',
          model: 'gpt-5.4',
          displayName: 'GPT',
          description: 'Fixture',
          isDefault: true,
          defaultReasoningEffort: 'medium',
          supportedReasoningEfforts: [{ reasoningEffort: 'medium', description: 'test' }]
        }
      ],
      nextCursor: null
    }
  if (method === 'account/read')
    result = {
      account: { type: 'chatgpt', email: 'synthetic@example.test', planType: 'plus' },
      requiresOpenaiAuth: true
    }
  if (method === 'config/read') result = { config: {}, origins: {}, layers: [] }
  if (method === 'thread/list') result = { data: [], nextCursor: null }
  if (method === 'thread/start' || method === 'thread/resume') {
    const c = p.config ?? {}

    const servers = {
      ...(c.mcp_servers ?? {}),
      ...Object.fromEntries(Object.entries(c).filter(([k]) => k.startsWith('mcp_servers.')))
    }
    for (const [k, v] of Object.entries(servers)) {
      if (k.includes('paseo') && v.url) api = v
    }
    result = {
      thread,
      cwd: process.cwd(),
      model: 'gpt-5.4',
      modelProvider: 'openai',
      approvalPolicy: 'never',
      sandbox: { type: 'readOnly' },
      reasoningEffort: 'medium'
    }
  }
  if (method === 'thread/read') result = { thread }
  if (method === 'turn/start') {
    result = { turn: { id: turnId, status: 'inProgress', items: [], error: null } }
    send({ id, result })
    notify('turn/started', { threadId, turn: result.turn })
    if (api) {
      const server = createServer(async (req, res) => {
        if (req.headers.authorization !== 'Bearer synthetic') {
          res.writeHead(403)
          res.end()
          return
        }
        res.setHeader('content-type', 'application/json')
        if (req.url === '/v1/studio') {
          res.end(
            JSON.stringify({
              profiles: [
                {
                  name: 'bob',
                  displayName: 'Bob',
                  ready: true,
                  search: true,
                  image: true,
                  audio: true,
                  model: 'gpt-image-2.5-flare'
                }
              ],
              selection: { search: 'bob', image: 'bob', audio: 'bob' },
              models: ['gpt-image-2.5-flare']
            })
          )
        } else if (req.url === '/v1/studio/run') {
          let d = ''
          for await (const chunk of req) d += chunk
          const body = JSON.parse(d)
          let result
          if (body.name === 'bob') {
            if (body.kind === 'search' && body.prompt === 'synthetic search')
              result = { text: 'synthetic source', image: null, model: null }
            if (
              body.kind === 'image' &&
              body.model === 'gpt-image-2.5-flare' &&
              ((body.prompt === 'generate' && !body.file) ||
                (body.prompt === 'edit' && body.file === png && body.mime === 'image/png'))
            ) {
              result = { text: '', image: png, model: body.model }
            }
            if (
              body.kind === 'audio' &&
              body.mime === 'audio/wav' &&
              body.file === Buffer.from('RIFF1234WAVEdata').toString('base64')
            ) {
              result = { text: 'fixture text', image: null, model: null }
            }
          }
          if (!result) res.writeHead(400)
          res.end(JSON.stringify(result ?? {}))
        } else {
          res.writeHead(404)
          res.end()
        }
      })
      await new Promise((r) => server.listen(Number(process.env.SVICHKA_PASEO_PORT), '127.0.0.1', r))
      try {
        await probe(api)
      } catch (e) {
        log('probe-error', e.name)
      } finally {
        server.close()
      }
    }
    notify('turn/completed', { threadId, turn: { ...result.turn, status: 'completed' } })
    continue
  }
  send({ id, result })
}
