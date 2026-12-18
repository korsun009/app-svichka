import { createHash, randomUUID } from 'node:crypto'
import type {} from 'electron'
import { cp, lstat, mkdir, mkdtemp, readFile, readdir, rename, rm, writeFile } from 'node:fs/promises'
import { homedir } from 'node:os'
import { dirname, isAbsolute, join, relative, resolve } from 'node:path'
import { invokeWindows, psQuote } from './windows-installation'

type Client = 'paseo' | 'pi'
type Operation = 'install' | 'remove'
type Environment = {
  local: string
  resources: string
  programFiles: string
  home: string
  run: (executable: string, args: string[]) => Promise<string>
}

const marker = '.svichka-managed.json'
const issue = (name = 'Failed'): never => {
  throw new Error('studio.integration' + name)
}
const conflict = (): never => issue('Conflict')
const same = (left: string, right: string) => resolve(left).toLowerCase() === resolve(right).toLowerCase()

async function stat(file: string) {
  try {
    return await lstat(file)
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code !== 'ENOENT') throw error
  }
}

async function json(file: string) {
  return JSON.parse((await readFile(file, 'utf8')).replace(/^\uFEFF/, ''))
}

async function fingerprint(root: string) {
  const hash = createHash('sha256')
  async function visit(dir: string) {
    const entries = (await readdir(dir)).sort()
    for (const name of entries) {
      const file = join(dir, name)
      const entry = await lstat(file)
      if (entry.isSymbolicLink()) conflict()
      if (dir === root && name === marker) continue
      hash.update(relative(root, file) + '\0')
      if (entry.isDirectory()) await visit(file)
      else if (entry.isFile() && entry.nlink === 1)
        hash.update(
          createHash('sha256')
            .update(await readFile(file))
            .digest()
        )
      else conflict()
    }
  }
  await visit(root)
  return hash.digest('hex')
}

// The CLI owns its configuration. We only read it to avoid taking over an existing installation.
async function registered(kind: Client, env: Environment, folder: string, installing: boolean) {
  if (kind === 'paseo') {
    const file = join(env.home, 'config.json')
    const config = (await stat(file)) ? await json(file) : {}
    if (installing && config.pluginsEnabled !== true) issue('Disabled')
    const record = config.plugins?.svichka
    if (!record) return false
    if (record.source !== 'directory' || typeof record.path !== 'string' || !same(record.path, folder)) conflict()
    return true
  }
  const profile = join(env.local, 'Pi-Coding-Agent', 'profile')
  const file = join(profile, 'settings.json')
  const settings = (await stat(file)) ? await json(file) : {}
  let managed = false
  for (const value of settings.packages ?? []) {
    const source = typeof value === 'string' ? value : value?.source
    if (typeof source !== 'string') continue
    if (/^(?:npm:|git:|https?:)/i.test(source)) {
      if (/svichka-pi|app-svichka/i.test(source)) conflict()
      continue
    }
    if (/^[\\/]{2}/.test(source)) continue
    const location = resolve(profile, source)
    if (same(location, folder)) {
      if (managed || typeof value !== 'string') conflict()
      managed = true
    } else {
      const manifest = join(location, 'package.json')
      if (
        (await stat(location))?.isDirectory() &&
        (await stat(manifest)) &&
        (await json(manifest)).name === 'svichka-pi'
      )
        conflict()
    }
  }
  return managed
}

async function runCli(file: string, args: string[]) {
  // Both official launchers are batch files. Only fixed arguments and absolute installation paths enter cmd.
  const values = [file, ...args]
  if (values.some((value) => /[\x00-\x1f"%!^&|<>]/.test(value))) issue()
  const command = '& ' + values.map(psQuote).join(' ')
  const result = await invokeWindows(
    [
      'Remove-Item Env:PASEO_HOST -ErrorAction SilentlyContinue',
      'Set-Location -LiteralPath ' + psQuote(dirname(file)),
      command,
      'exit $LASTEXITCODE'
    ].join('\n'),
    60_000
  )
  return result.stdout
}

export function createIntegrationInstaller(env: Environment) {
  const running = new Set<Client>()
  return async (kind: Client, action: Operation): Promise<void> => {
    if (!['paseo', 'pi'].includes(kind) || !['install', 'remove'].includes(action) || running.has(kind)) issue()
    running.add(kind)
    try {
      if (![env.local, env.resources, env.programFiles, env.home].every(isAbsolute)) issue('Unavailable')
      const launcher =
        kind === 'paseo'
          ? join(env.programFiles, 'Paseo', 'resources', 'bin', 'paseo.cmd')
          : join(env.local, 'Pi-Coding-Agent', 'pi.cmd')
      const source = join(env.resources, 'integrations', kind)
      const base = join(env.local, 'Svichka', 'integrations', 'packages')
      const folder = join(base, kind)
      const install = action === 'install'
      for (const dir of [join(env.local, 'Svichka'), dirname(base), base, folder]) {
        const info = await stat(dir)
        if (info && !info.isDirectory()) conflict()
      }
      const attached = await registered(kind, env, folder, install)
      const present = !!(await stat(folder))
      if (!present && attached) conflict()
      if (!install && !present) return
      if (!(await stat(launcher))?.isFile()) issue('Unavailable')

      let current: string | undefined
      if (present) {
        const stamp = join(folder, marker)
        if (!(await stat(stamp))?.isFile()) conflict()
        const record = await json(stamp)
        current = await fingerprint(folder)
        if (record.client !== kind || record.sha256 !== current) conflict()
      }
      const paseo = (...args: string[]) => env.run(launcher, ['--home', env.home, 'plugin', ...args, '--json'])
      if (!install) {
        if (attached) {
          if (kind === 'pi') await env.run(launcher, ['remove', folder])
          else await paseo('remove', 'svichka')
          if (await registered(kind, env, folder, false)) issue()
        }
        if ((await fingerprint(folder)) !== current) conflict()
        await rm(folder, { recursive: true })
        return
      }

      if ((await json(join(source, 'package.json'))).name !== 'svichka-' + kind) issue()
      const checksum = await fingerprint(source)
      const changed = current !== checksum
      const previous = join(base, kind + '-previous-' + randomUUID())
      if (changed) {
        await mkdir(base, { recursive: true })
        const staging = await mkdtemp(join(base, kind + '-install-'))
        try {
          await cp(source, staging, { recursive: true })
          if ((await fingerprint(staging)) !== checksum) issue()
          await writeFile(join(staging, marker), JSON.stringify({ client: kind, sha256: checksum }), { flag: 'wx' })
          if (present) await rename(folder, previous)
          try {
            await rename(staging, folder)
          } catch (error) {
            if (present) await rename(previous, folder)
            throw error
          }
        } finally {
          await rm(staging, { recursive: true, force: true })
        }
      }
      try {
        if (kind === 'pi') {
          if (!attached) await env.run(launcher, ['install', folder])
        } else {
          if (!attached) await paseo('install', folder, '--id', 'svichka')
          else if (changed) await paseo('reload', 'svichka')
          const list = JSON.parse(await paseo('ls', 'svichka'))
          if (
            !list.some(
              (item: { id: string; path: string; status: string }) =>
                item.id === 'svichka' && item.status === 'running' && same(item.path, folder)
            )
          )
            issue()
        }
        if (!(await registered(kind, env, folder, true))) issue()
      } catch (error) {
        // A newly registered path must remain valid even if the status query failed.
        if (changed && (await fingerprint(folder)) === checksum) {
          if (present) {
            await rm(folder, { recursive: true })
            await rename(previous, folder)
            if (attached && kind === 'paseo') await paseo('reload', 'svichka').catch(() => undefined)
          } else if (!(await registered(kind, env, folder, false))) await rm(folder, { recursive: true })
        }
        throw error
      }
      if (present && changed) await rm(previous, { recursive: true })
    } catch (error) {
      if (error instanceof Error && /^studio\.integration(Conflict|Unavailable|Disabled)$/.test(error.message))
        throw error
      issue()
    } finally {
      running.delete(kind)
    }
  }
}

let installer: ReturnType<typeof createIntegrationInstaller> | undefined
export function installIntegration(kind: Client, action: Operation): Promise<void> {
  installer ??= createIntegrationInstaller({
    resources: process.resourcesPath,
    local: process.env.LOCALAPPDATA ?? '',
    programFiles: process.env.ProgramW6432 ?? process.env.ProgramFiles ?? '',
    home: process.env.PASEO_HOME || join(homedir(), '.paseo'),
    run: runCli
  })
  return installer(kind, action)
}
