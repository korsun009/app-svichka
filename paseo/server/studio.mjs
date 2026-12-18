import { execFile } from 'node:child_process'
import { createHash, randomUUID } from 'node:crypto'
import { lstat, open, readFile, realpath, writeFile } from 'node:fs/promises'
import path from 'node:path'

export const kinds = ['search', 'image', 'audio']
export const providerId = (name) => 'svichka-' + createHash('sha256').update(name).digest('hex').slice(0, 24)
const maxBytes = 8 * 1024 * 1024
const previewBytes = 24 * 1024 * 1024
const permissions = ['tools', 'chat', 'open', 'configure']
const fail = (code) => {
  throw new Error(code)
}
const dpapi = [
  '$ErrorActionPreference="Stop"',
  'Add-Type -AssemblyName System.Security',
  '$bytes=[Convert]::FromBase64String([Console]::In.ReadToEnd())',
  '$plain=[Security.Cryptography.ProtectedData]::Unprotect($bytes,$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)',
  '[Console]::Out.Write([Convert]::ToBase64String($plain))'
].join(';')

function decrypt(protectedKey) {
  if (process.platform !== 'win32' || !protectedKey) fail('denied')
  return new Promise((resolve, reject) => {
    const executable = path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
    const child = execFile(
      executable,
      ['-NoProfile', '-NonInteractive', '-Command', dpapi],
      { windowsHide: true, timeout: 6000, maxBuffer: 16384 },
      (err, out) => {
        if (err || !out) reject(new Error('denied'))
        else resolve(Buffer.from(out, 'base64').toString('utf8'))
      }
    )
    child.stdin.on('error', () => reject(new Error('denied')))
    child.stdin.end(protectedKey)
  })
}

export async function loadConfig(app, env = process.env) {
  if (app !== 'paseo' && app !== 'pi') fail('denied')
  const prefix = 'SVICHKA_' + app.toUpperCase() + '_'
  let settings = {}
  let key = env[prefix + 'KEY']
  if (key) {
    for (const p of permissions) settings[p] = env[prefix + p.toUpperCase()] === '1'
    settings.language = env[prefix + 'LANGUAGE']
    settings.port = Number(env[prefix + 'PORT'] ?? 8766)
  } else {
    try {
      if (!env.LOCALAPPDATA || !path.isAbsolute(env.LOCALAPPDATA)) fail('denied')
      const file = path.join(env.LOCALAPPDATA, 'Svichka', 'integrations', app + '.json')
      settings = JSON.parse((await readFile(file, 'utf8')).replace(/^\uFEFF/, ''))
      key = await decrypt(settings.protectedKey)
    } catch {
      fail('denied')
    }
  }
  const port = settings.port ?? 8766
  if (!Number.isInteger(port) || port < 1 || port > 65535 || !key || /[\r\n]/.test(key)) fail('denied')
  return {
    key,
    port,
    language: settings.language ?? 'en',
    tools: settings.tools === true,
    chat: settings.chat === true,
    configure: settings.configure === true,
    open: settings.open === true
  }
}

export function attachTools(request, tools) {
  if (request.purpose !== 'interactive' || !request.capabilities?.tools) return
  const blocked = new Set([...request.capabilities.disabledTools, ...request.tools.map((t) => t.name)])
  const added = tools.filter((tool) => !blocked.has(tool.name))
  const env = request.provider === 'pi' ? { ...request.env, SVICHKA_ATTACHED_BY_PASEO: '1' } : request.env
  return { ...request, env, tools: [...request.tools, ...added] }
}

function decode(base64, limit = maxBytes) {
  if (typeof base64 !== 'string' || base64.length > 4 * Math.ceil(limit / 3)) fail('file')
  const bytes = Buffer.from(base64, 'base64')
  if (bytes.length > limit || !bytes.length || bytes.toString('base64') !== base64) fail('file')
  return bytes
}

// Keep credentials, symlinks, device paths, NTFS streams and disguised text out of uploads.
function mimeOf(bytes, kind, extension) {
  const magic = bytes.toString('hex', 0, 8)
  const tag = bytes.toString('latin1', 0, 12)
  const types =
    kind === 'image'
      ? [
          ['image/png', ['png'], magic === '89504e470d0a1a0a'],
          ['image/jpeg', ['jpeg', 'jpg'], magic.startsWith('ffd8ff')],
          ['image/webp', ['webp'], tag.startsWith('RIFF') && tag.endsWith('WEBP')]
        ]
      : [
          ['audio/wav', ['wav'], tag.startsWith('RIFF') && tag.endsWith('WAVE')],
          ['audio/mpeg', ['mp3'], tag.startsWith('ID3') || (bytes[0] === 255 && (bytes[1] & 224) === 224)],
          ['audio/mp4', ['m4a', 'mp4'], tag.slice(4, 8) === 'ftyp'],
          ['audio/ogg', ['ogg', 'oga'], tag.startsWith('OggS')],
          ['audio/webm', ['webm'], magic.startsWith('1a45dfa3')]
        ]
  return types.find(([, suffixes, valid]) => valid && suffixes.includes(extension))?.[0] ?? fail('file')
}

async function upload(cwd, filename, kind, maxSize = maxBytes) {
  try {
    if (!cwd || !path.isAbsolute(cwd) || typeof filename !== 'string' || /[:\x00-\x1f]/.test(filename)) fail('file')
    const parts = filename.split(/[\\/]/)
    if (
      parts.some(
        (p) => !p || p === '.' || p === '..' || /[. ]$/.test(p) || /^(con|prn|aux|nul|com\d|lpt\d)(\.|$)/i.test(p)
      )
    )
      fail('file')
    const root = await realpath(cwd)
    let target = root
    for (const part of parts) {
      target = path.join(target, part)
      if ((await lstat(target)).isSymbolicLink()) fail('file')
    }
    const canonical = await realpath(target)
    const rel = path.relative(root, canonical)
    if (rel.startsWith('..') || path.isAbsolute(rel)) fail('file')
    const before = await lstat(canonical)
    if (!before.isFile() || before.size > maxSize || before.nlink !== 1) fail('file')
    const handle = await open(canonical, 'r')
    try {
      const current = await handle.stat()
      if (
        current.dev !== before.dev ||
        current.ino !== before.ino ||
        current.size !== before.size ||
        current.nlink !== 1
      )
        fail('file')
      const bytes = Buffer.alloc(current.size)
      const { bytesRead } = await handle.read(bytes)
      if (bytesRead !== current.size) fail('file')
      return {
        mime: mimeOf(bytes, kind, path.extname(canonical).slice(1).toLowerCase()),
        file: bytes.toString('base64')
      }
    } finally {
      await handle.close()
    }
  } catch {
    fail('file')
  }
}

function limit(window) {
  return typeof window?.percentLeft === 'number'
    ? { percentLeft: window.percentLeft, resetAt: window.resetAt ?? null }
    : null
}

export function createStudio(config, transport = fetch) {
  async function request(settings, route, body, signal) {
    let response
    try {
      const timer = AbortSignal.timeout(route === 'studio/run' ? 245000 : 5000)
      response = await transport('http://127.0.0.1:' + settings.port + '/v1/' + route, {
        method: body ? 'POST' : 'GET',
        redirect: 'error',
        signal: signal ? AbortSignal.any([timer, signal]) : timer,
        headers: { Authorization: 'Bearer ' + settings.key, 'Content-Type': 'application/json' },
        body: body ? JSON.stringify(body) : undefined
      })
    } catch {
      fail('offline')
    }
    if ([401, 403].includes(response.status)) fail('denied')
    if (response.status === 429) fail('quota')
    if (response.status === 413) fail('file')
    if (!response.ok) fail('rejected')
    if (route === 'studio/open' || route === 'studio/configure') return
    try {
      return await response.json()
    } catch {
      fail('offline')
    }
  }
  const catalog = async () => request(await config(), 'studio')
  async function view() {
    const settings = await config()
    const [studio, limits] = await Promise.all([
      request(settings, 'studio'),
      request(settings, 'limits').catch(() => [])
    ])
    const profiles = studio.profiles.map(({ name, displayName, ready, search, image, audio, model }) => {
      const row = limits.find((l) => l.name === name)
      return {
        name,
        displayName,
        ready,
        search,
        image,
        audio,
        model,
        chatProvider: providerId(name),
        fiveHour: limit(row?.fiveHour),
        weekly: limit(row?.weekly),
        monthly: limit(row?.monthly)
      }
    })
    const { search, image, audio } = studio.selection
    return {
      profiles,
      selection: { search, image, audio },
      models: studio.models,
      tools: settings.tools === true,
      configure: settings.configure === true,
      open: settings.open === true
    }
  }

  /** @param {string} [cwd] @param {AbortSignal} [signal] */
  async function run(kind, input, cwd = undefined, signal = undefined) {
    const settings = await config()
    if (!settings.tools || !kinds.includes(kind)) fail('denied')
    const state = await request(settings, 'studio', undefined, signal)
    const profile = state.profiles.find((p) => p.name === state.selection[kind])
    if (!profile?.ready || !profile[kind]) fail('unavailable')
    if (input.expected && input.expected !== profile.name) fail('changed')
    const body = { kind, name: profile.name }
    if (kind !== 'audio') {
      if (!input.prompt?.trim()) fail('unavailable')
      body.prompt = input.prompt
    }
    if (kind === 'image') {
      if (!state.models.includes(profile.model)) fail('unavailable')
      if (input.expectedModel && input.expectedModel !== profile.model) fail('changed')
      body.model = profile.model
    }
    if (kind === 'audio' && input.recording) {
      const bytes = decode(input.recording)
      body.mime = mimeOf(bytes, kind, 'webm')
      body.file = input.recording
    } else if (kind === 'audio' || (kind === 'image' && input.file)) {
      Object.assign(body, await upload(cwd, input.file, kind))
    }
    const result = await request(settings, 'studio/run', body, signal)
    const text = typeof result.text === 'string' ? result.text : ''
    if (kind !== 'image') return { text }
    const bytes = decode(result.image, previewBytes)
    mimeOf(bytes, 'image', 'png')
    let file
    if (cwd) {
      file = 'svichka-' + randomUUID() + '.png'
      try {
        await writeFile(path.join(await realpath(cwd), file), bytes, { flag: 'wx' })
      } catch {
        fail('save')
      }
    }
    return { text, file, image: result.image, model: profile.model }
  }
  return {
    config,
    catalog,
    view,
    run,
    async preview(cwd, file) {
      if (!cwd || !/^svichka-[0-9a-f-]{36}\.png$/.test(file)) fail('file')
      const settings = await config()
      if (!settings.tools) fail('denied')
      await request(settings, 'studio')
      return (await upload(cwd, file, 'image', previewBytes)).file
    },
    async open() {
      const settings = await config()
      if (!settings.open) fail('denied')
      await request(settings, 'studio/open', {})
    },
    async configure(body) {
      const settings = await config()
      if (!settings.configure) fail('denied')
      await request(settings, 'studio/configure', body)
    }
  }
}
