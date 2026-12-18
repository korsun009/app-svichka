import { _electron as electron, expect, test as base, type ElectronApplication, type Page } from '@playwright/test'
import { execFile } from 'node:child_process'
import { promisify } from 'node:util'
import { createHash, generateKeyPairSync, sign } from 'node:crypto'
import { createServer } from 'node:http'
import { mkdir, mkdtemp, readFile, readdir, writeFile } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { basename, dirname, isAbsolute, join } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'

const require = createRequire(import.meta.url)
const desktop = fileURLToPath(new URL('../../', import.meta.url))
export const firstAuth = { tokens: { access_token: 'synthetic-first-sign-in', account_id: 'fixture-weekly' } }
export const secondAuth = { tokens: { access_token: 'synthetic-second-sign-in', account_id: 'fixture-dual' } }
export const refreshedAuth = { tokens: { access_token: 'synthetic-refreshed-first-sign-in', account_id: 'fixture-weekly' } }
export const first = 'Личный тестовый профиль'
export const second = 'Рабочий тестовый профиль'
const config = 'model = "fixture-only"\ncli_auth_credentials_store = "file"\n'
const session = '{"type":"fixture-only-session"}\n'

export type Fixture = { app: ElectronApplication; page: Page; root: string; authPath: string; home: string; launchAgain: () => Promise<void>;
  restart: () => Promise<Page>; feed: Awaited<ReturnType<typeof startTestReleaseFeed>> | null }

export const test = base.extend<{ fixture: Fixture; releaseFeed: boolean; resetFeed: boolean; switchRecovery: boolean; downloads: string[] }>({
  switchRecovery: [false, { option: true }],
  resetFeed: [false, { option: true }],
  releaseFeed: [false, { option: true }],
  downloads: async ({}, use) => { await use([]) },
  // A first launch can include a cold .NET startup and migration. Give setup its
  // own budget so it cannot consume the scenario's 90 seconds or abort navigation.
  fixture: [async ({ releaseFeed, resetFeed, switchRecovery, downloads }, use, info) => {
    const backend = process.env.CODEX_SWITCHER_CORE_BACKEND ?? ''
    if (!isAbsolute(backend) || basename(backend) !== 'ProfileCoreBackend.exe') {
      throw new Error('Set CODEX_SWITCHER_CORE_BACKEND to the absolute path to the built ProfileCoreBackend.exe.')
    }
    // Each launch starts with a new database and Codex home within Playwright's output.
    await mkdir(info.outputDir, { recursive: true })
    const root = await mkdtemp(join(info.outputDir, 'profile-core-'))
    const home = join(root, '.codex')
    const authPath = join(home, 'auth.json')
    const path = (name: string) => join(root, name)
    for (const directory of ['.codex/sessions', 'database', 'electron', 'electron-session', 'crashes',
      'recent', 'temp', 'logs', 'roaming', 'local']) {
      await mkdir(path(directory), { recursive: true })
    }
    await Promise.all([
      writeFile(path('fixture.marker'), 'profile-core-v1'),
      writeFile(authPath, JSON.stringify(firstAuth)),
      writeFile(join(home, 'config.toml'), config),
      writeFile(join(home, 'sessions', 'synthetic.jsonl'), session)
    ])

    const env: NodeJS.ProcessEnv = {}
    for (const name of ['ComSpec', 'PATH', 'SystemDrive', 'SystemRoot', 'WINDIR', 'ProgramFiles', 'ProgramFiles(x86)', 'DOTNET_ROOT']) {
      const value = process.env[name]
      if (value) env[name] = value
    }
    const feed = releaseFeed ? await startTestReleaseFeed(root, downloads, resetFeed) : null
    const fixtureMain = join(desktop, 'tests', 'e2e', 'fixtures', 'profile-core-main.mjs')
    const launchEnv = {
        ...env,
        APPDATA: path('roaming'),
        LOCALAPPDATA: path('local'),
        USERPROFILE: root,
        HOME: root,
        TEMP: path('temp'),
        TMP: path('temp'),
        CODEX_HOME: home,
        CODEX_SWITCHER_DATA_DIR: path('database'),
        CODEX_SWITCHER_E2E: '1',
        CODEX_SWITCHER_E2E_USER_DATA: path('electron'),
        CODEX_SWITCHER_CORE_ROOT: root,
        ...(switchRecovery ? { CODEX_SWITCHER_FIXTURE_RECOVERY: '1' } : {}),
        ...(feed ? { CODEX_SWITCHER_E2E_UPDATE_URL: feed.url } : {}),
        CODEX_SWITCHER_BACKEND: backend
    }
    const executablePath: string = require('electron')
    const launchAgain = async () => {
      await promisify(execFile)(executablePath, [fixtureMain], { cwd: desktop, env: launchEnv, timeout: 20_000 })
    }
    const start = () => electron.launch({ executablePath, cwd: desktop, args: [fixtureMain], env: launchEnv })
    let app = await start()
    const mainOutput: string[] = []
    const capture = (chunk: Buffer) => { mainOutput.push(chunk.toString()) }
    app.process().stdout?.on('data', capture)
    app.process().stderr?.on('data', capture)
    try {
      const page = await app.firstWindow({ timeout: 120_000 })
      const errors: string[] = []
      page.on('pageerror', error => errors.push(error.message))
      page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
      expect(await app.evaluate(({ app }) => ({
        packaged: app.isPackaged,
        roaming: app.getPath('appData'),
        userData: app.getPath('userData'),
        session: app.getPath('sessionData')
      }))).toEqual({ packaged: false, roaming: path('roaming'), userData: path('electron'), session: path('electron-session') })
      // Cold startup opens the window before the test backend finishes opening the new database.
      await expect(page.getByRole('heading', { name: 'Аккаунты Codex', exact: true })).toBeVisible({ timeout: 20_000 })
      await expect(page).toHaveURL(pathToFileURL(join(desktop, 'out', 'renderer', 'index.html')).href)
      await expect(page).toHaveTitle('Svichka')
      await expect(page.getByRole('img', { name: /^Svichka · Версия / })).toBeVisible()
      await expect(page.getByRole('heading', { name: 'Профилей пока нет', exact: true })).toBeVisible()
      const restart = async () => {
        await app.close()
        app = await start()
        app.process().stdout?.on('data', capture)
        app.process().stderr?.on('data', capture)
        const next = await app.firstWindow()
        next.on('pageerror', error => errors.push(error.message))
        await expect(next.getByRole('heading', { name: 'Аккаунты Codex', exact: true })).toBeVisible()
        return next
      }
      await use({ app, page, root, home, authPath, launchAgain, restart, feed })
      expect(errors).toEqual([])
      expect(await readFile(join(home, 'config.toml'), 'utf8')).toBe(config)
      expect(await readFile(join(home, 'sessions', 'synthetic.jsonl'), 'utf8')).toBe(session)
    } finally {
      try {
        await app.close()
      } finally {
        await feed?.close()
        const diagnostic = await readFile(path('fixture-errors.log'), 'utf8').catch((error: NodeJS.ErrnoException) => {
          if (error.code === 'ENOENT') return ''
          throw error
        })
        if (diagnostic || info.status !== info.expectedStatus) {
          await info.attach('isolated-main-process', { body: mainOutput.join('') + '\n' + diagnostic, contentType: 'text/plain' })
        }
        expect(diagnostic, 'An unexpected native error occurred in the isolated main process').toBe('')
      }
    }
  }, { timeout: 180_000 }]
})

export function profile(page: Page, displayName: string) {
  return page.locator('.profile-card').filter({ has: page.getByRole('heading', { name: displayName, exact: true }) })
}

export function button(scope: Page | ReturnType<Page['getByRole']>, name: string) {
  return scope.getByRole('button', { name, exact: true })
}

export function cardButton(page: Page, displayName: string, name: string) {
  return button(profile(page, displayName), name)
}

export async function expectActiveProfile(page: Page, displayName: string) {
  await expect(profile(page, displayName).getByText('Активный профиль', { exact: true })).toHaveCount(1, { timeout: 15_000 })
  await expect(page.locator('.profile-card.is-active')).toHaveCount(1)
}

export async function saveCurrentLogin(page: Page) {
  await button(page, 'Создать профиль').click()
  const dialog = page.getByRole('dialog')
  await dialog.getByLabel('Название профиля', { exact: true }).fill(first)
  await dialog.getByRole('radio', { name: 'Разработка', exact: true }).check()
  await button(dialog, 'Сохранить текущий вход').click()
  await button(dialog, 'Сохранить вход').click()
  await expectActiveProfile(page, first)
}

export async function beginNewLogin(page: Page, displayName: string) {
  await button(page, 'Создать профиль').click()
  const dialog = page.getByRole('dialog')
  await dialog.getByLabel('Название профиля', { exact: true }).fill(displayName)
  await button(dialog, 'Далее').click()
  await button(dialog, 'Открыть Codex для входа').click()
  await expect(button(dialog, 'Я вошёл')).toBeEnabled()
}

export async function addSecondLogin(fixture: Fixture) {
  const { page, authPath } = fixture
  await beginNewLogin(page, second)
  await expectMissing(authPath)
  // The external Codex sign-in is replaced by writing a known synthetic token.
  await writeFile(authPath, JSON.stringify(secondAuth))
  await button(page.getByRole('dialog'), 'Я вошёл').click()
  await expectActiveProfile(page, second)
}

export async function activeMarker(fixture: Fixture): Promise<{ activeProfile: string; lastSwitchUtc: string }> {
  return JSON.parse(await readFile(join(fixture.home, '_account_profiles', 'active-profile.json'), 'utf8'))
}

export async function lifecycle(fixture: Fixture): Promise<string[]> {
  return (await readFile(join(fixture.root, 'lifecycle.log'), 'utf8')).trim().split('\n')
}

export async function expectStoredCredential(fixture: Fixture, name: string) {
  const directory = join(fixture.home, '_account_profiles', name)
  expect(await readdir(directory)).toContain('auth.dpapi')
  await expectMissing(join(directory, 'auth.json'))
}

export async function expectMissing(path: string) {
  expect(await readdir(dirname(path))).not.toContain(basename(path))
}

export function hash(auth: typeof firstAuth): string {
  return createHash('sha256').update(JSON.stringify(auth)).digest('hex')
}

export async function authHash(path: string): Promise<string> {
  return createHash('sha256').update(await readFile(path)).digest('hex')
}

async function startTestReleaseFeed(root: string, downloads: string[], resetFeed: boolean) {
  const bundledResets = JSON.parse(await readFile(join(desktop, '..', 'codex-reset-announcements.json'), 'utf8')) as { revision: number }
  // Reset-only fixtures must not announce a synthetic application update.
  const version = resetFeed ? '0.0.1' : '99.0.1'
  const name = `Svichka-${version}-x64-Portable.zip`
  const bytes = Buffer.from('local update transport only; never launched')
  const keys = generateKeyPairSync('ed25519')
  await writeFile(join(root, 'release-test-public.pem'), keys.publicKey.export({ type: 'spki', format: 'pem' }))
  const release = { tag_name: 'v' + version, draft: false, prerelease: false, assets: [
    { name: 'switcher-updates.json', size: 1000 }, { name, size: bytes.length }
  ] }
  const manifest = Buffer.from(JSON.stringify({ schema: 1, product: 'app.codexaccountswitcher.desktop', version,
    artifacts: [{ kind: 'portable', arch: 'x64', name, size: bytes.length, sha256: createHash('sha256').update(bytes).digest('hex') }] }))
  const envelope = { schema: 1, keyId: 'local-test', payload: manifest.toString('base64'),
    signature: sign(null, manifest, keys.privateKey).toString('base64') }
  let revision = 3, resetResponse = 200, lastResetStatus = 0
  const server = createServer((request, response) => {
    if (request.url?.endsWith('/releases/latest')) { response.end(JSON.stringify(release)); return }
    if (request.url?.endsWith('/switcher-updates.json')) { response.end(JSON.stringify(envelope)); return }
    if (request.url?.endsWith('/codex-reset-announcements.json')) {
      const etag = '"fixture-' + revision + '"'
      lastResetStatus = resetResponse !== 200 ? resetResponse : request.headers['if-none-match'] === etag ? 304 : 200
      response.setHeader('ETag', etag)
      if (lastResetStatus !== 200) { response.writeHead(lastResetStatus).end(); return }
      const blocks = [{ text: 'Синтетический сброс. ' }, { text: 'Источник', href: 'https://example.com/reset' }]
      const announcements = resetFeed && revision < 5 ? [{ id: revision === 3 ? 'synthetic' : 'active', scheduledUtc: '2026-04-04', kind: 'banked',
        probability: 'high', execution: 'reported', placement: revision === 3 ? 'history' : 'current', messages: { ru: blocks, en: blocks, zh: blocks } }] : []
      response.end(JSON.stringify({ schemaVersion: 1, revision: revision + bundledResets.revision, announcements })); return
    }
    if (request.url?.endsWith('/codex-compatibility.json')) {
      response.end(JSON.stringify({ schemaVersion: 1, revision: 1, versions: [] })); return
    }
    if (request.url?.endsWith('/' + name)) {
      downloads.push(version)
      response.end(bytes)
      return
    }
    response.writeHead(404).end()
  })
  await new Promise<void>((resolve, reject) => {
    server.once('error', reject).listen(0, '127.0.0.1', resolve)
  })
  const address = server.address()
  if (!address || typeof address === 'string') throw new Error('No fixture feed port')
  return { serveResets(next: number, status = 200) { revision = next; resetResponse = status },
    resetStatus: () => lastResetStatus,
    url: `http://127.0.0.1:${address.port}/`,
    close: () => new Promise<void>((resolve, reject) => server.close(error => error ? reject(error) : resolve())) }
}
