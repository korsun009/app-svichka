import { chooseOption } from './choose-option'
import { _electron as electron, expect, test as base, type ElectronApplication, type Page } from '@playwright/test'
import { createHash, generateKeyPairSync, sign } from 'node:crypto'
import { createServer } from 'node:http'
import { mkdir, mkdtemp, readFile, readdir, writeFile } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { basename, dirname, isAbsolute, join } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'

const require = createRequire(import.meta.url)
const desktop = fileURLToPath(new URL('../../', import.meta.url))
const firstAuth = { tokens: { access_token: 'synthetic-first-sign-in', account_id: 'fixture-weekly' } }
const secondAuth = { tokens: { access_token: 'synthetic-second-sign-in', account_id: 'fixture-dual' } }
const refreshedAuth = { tokens: { access_token: 'synthetic-refreshed-first-sign-in', account_id: 'fixture-weekly' } }
const first = 'Личный тестовый профиль'
const second = 'Рабочий тестовый профиль'
const config = 'model = "fixture-only"\ncli_auth_credentials_store = "file"\n'
const session = '{"type":"fixture-only-session"}\n'

type Fixture = { app: ElectronApplication; page: Page; root: string; authPath: string; home: string }

const test = base.extend<{ fixture: Fixture; releaseFeed: boolean; downloads: string[] }>({
  releaseFeed: [false, { option: true }],
  downloads: async ({}, use) => { await use([]) },
  fixture: async ({ releaseFeed, downloads }, use, info) => {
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
    const feed = releaseFeed ? await startTestReleaseFeed(root, downloads) : null
    const app = await electron.launch({
      executablePath: require('electron'),
      cwd: desktop,
      args: [join(desktop, 'tests', 'e2e', 'fixtures', 'profile-core-main.mjs')],
      env: {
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
        ...(feed ? { CODEX_SWITCHER_E2E_UPDATE_URL: feed.url } : {}),
        CODEX_SWITCHER_BACKEND: backend
      }
    })
    try {
      const page = await app.firstWindow()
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
      await use({ app, page, root, home, authPath })
      expect(errors).toEqual([])
      expect(await readFile(join(home, 'config.toml'), 'utf8')).toBe(config)
      expect(await readFile(join(home, 'sessions', 'synthetic.jsonl'), 'utf8')).toBe(session)
    } finally {
      await app.close()
      await feed?.close()
    }
  }
})

test('adds profiles, switches accounts, restarts with refreshed credentials, then renames and deletes', async ({ fixture }) => {
  const { page, authPath } = fixture
  await saveCurrentLogin(page)
  const firstMarker = await activeMarker(fixture)
  expect(await authHash(authPath)).toBe(hash(firstAuth))
  await expectStoredCredential(fixture, firstMarker.activeProfile)

  await addSecondLogin(fixture)
  const secondMarker = await activeMarker(fixture)
  expect(secondMarker.activeProfile).not.toBe(firstMarker.activeProfile)
  await expectStoredCredential(fixture, secondMarker.activeProfile)

  await cardButton(page, first, 'Переключить').click()
  await expect(page.getByRole('status').filter({ hasText: `Активный профиль — «${first}».` })).toBeVisible()
  await expectActiveProfile(page, first)
  expect(await authHash(authPath)).toBe(hash(firstAuth))
  expect((await activeMarker(fixture)).activeProfile).toBe(firstMarker.activeProfile)

  // Codex can refresh its access credentials after the snapshot was saved.
  await writeFile(authPath, JSON.stringify(refreshedAuth))
  await cardButton(page, first, 'Перезапустить').click()
  await expect(page.getByRole('status').filter({ hasText: `Codex перезапущен под профилем «${first}».` })).toBeVisible()
  await expectActiveProfile(page, first)
  expect(await authHash(authPath)).toBe(hash(refreshedAuth))
  expect((await activeMarker(fixture)).activeProfile).toBe(firstMarker.activeProfile)
  expect((await lifecycle(fixture)).slice(-4)).toEqual([
    `stop ${hash(secondAuth)}`, `launch ${hash(firstAuth)}`,
    `stop ${hash(refreshedAuth)}`, `launch ${hash(refreshedAuth)}`
  ])

  const renamed = 'Переименованный профиль 🧪'
  await cardButton(page, second, `Настройки профиля «${second}»`).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByLabel('Название профиля', { exact: true }).fill(renamed)
  await button(dialog, 'Сохранить').click()
  await expect(profile(page, renamed)).toBeVisible()
  await expect(profile(page, second)).toHaveCount(0)
  await expectStoredCredential(fixture, secondMarker.activeProfile)

  await cardButton(page, renamed, `Удалить профиль «${renamed}»`).click()
  await button(dialog, 'Отмена').click()
  await expect(profile(page, renamed)).toBeVisible()
  await expectStoredCredential(fixture, secondMarker.activeProfile)
  await cardButton(page, renamed, `Удалить профиль «${renamed}»`).click()
  await button(dialog, 'Удалить').click()
  await expect(profile(page, renamed)).toHaveCount(0)
  await expectMissing(join(fixture.home, '_account_profiles', secondMarker.activeProfile))
  await page.reload()
  await expectActiveProfile(page, first)
  await expect(profile(page, renamed)).toHaveCount(0)
  expect(await authHash(authPath)).toBe(hash(refreshedAuth))
})

test('rejects incomplete sign-in, cancels it, and rolls back a failed switch after replacing auth', async ({ fixture }) => {
  const { page, root, authPath } = fixture
  await saveCurrentLogin(page)
  await beginNewLogin(page, 'Отменённый тестовый профиль')
  await expectMissing(authPath)
  const dialog = page.getByRole('dialog')
  await button(dialog, 'Я вошёл').click()
  await expect(dialog.getByRole('alert')).toContainText('ещё нет рабочего входа')
  await expect(button(dialog, 'Отменить вход')).toBeEnabled()
  await button(dialog, 'Отменить вход').click()
  await expectActiveProfile(page, first)
  await expect(profile(page, 'Отменённый тестовый профиль')).toHaveCount(0)
  expect(await authHash(authPath)).toBe(hash(firstAuth))

  await addSecondLogin(fixture)
  const before = await activeMarker(fixture)
  await writeFile(join(root, 'fail-next-launch'), '')
  await cardButton(page, first, 'Переключить').click()
  const error = page.getByRole('alert').filter({ hasText: `Не удалось запустить Codex под профилем «${first}».` })
  await expect(error).toContainText('предыдущий вход восстановлен')
  await expectActiveProfile(page, second)
  await expect(cardButton(page, first, 'Переключить')).toBeEnabled()
  expect(await authHash(authPath)).toBe(hash(secondAuth))
  expect(await activeMarker(fixture)).toEqual(before)
  expect((await lifecycle(fixture)).slice(-4)).toEqual([
    `stop ${hash(secondAuth)}`, `launch-failed ${hash(firstAuth)}`,
    `confirm-stopped ${hash(firstAuth)}`, `launch ${hash(secondAuth)}`
  ])

  await button(page, 'Копии и логи').click()
  await expect(button(page, 'Резервные копии')).toHaveAttribute('aria-pressed', 'true')
  const backups = await readdir(join(fixture.home, '_account_switcher_backups'))
  expect(backups.length).toBeGreaterThanOrEqual(3)
  await expect(page.getByRole('button', { name: 'Восстановить', exact: true })).toHaveCount(backups.length)
  for (const name of backups) {
    const files = await readdir(join(fixture.home, '_account_switcher_backups', name))
    expect(files).toContain('auth.dpapi')
    expect(files).not.toContain('auth.json')
    await expect(page.getByRole('article').filter({ hasText: name }).getByText('Проверена', { exact: true })).toBeVisible()
  }
})

test('shares refreshed profile limits and keeps the cards aligned at the minimum window size', async ({ fixture }, info) => {
  const { app, page, root } = fixture
  await saveCurrentLogin(page)
  await addSecondLogin(fixture)
  const renamed = 'Рабочий тестовый профиль с очень длинным названием'
  await cardButton(page, second, `Настройки профиля «${second}»`).click()
  await page.getByRole('dialog').getByLabel('Название профиля', { exact: true }).fill(renamed)
  await button(page.getByRole('dialog'), 'Сохранить').click()
  await expect(profile(page, renamed)).toBeVisible()
  const nav = page.getByRole('navigation')
  await button(nav, 'Лимиты Codex').click()
  await button(page, 'Обновить').click()
  const weekly = page.getByRole('article').filter({ has: page.getByRole('heading', { name: first, exact: true }) })
  const dual = page.getByRole('article').filter({ has: page.getByRole('heading', { name: renamed, exact: true }) })
  await expect(weekly.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '61')
  await expect(weekly.getByText('5 часов')).toHaveCount(0)
  await expect(weekly.getByText('Подписка · Pro 100')).toBeVisible()
  await expect(dual.getByText('Подписка неизвестна')).toBeVisible()
  await expect(dual.getByRole('progressbar')).toHaveCount(2)
  await expect(dual.getByRole('progressbar', { name: /5 часов/ })).toHaveAttribute('aria-valuenow', '0')
  await expect(dual.getByRole('progressbar', { name: /Неделя/ })).toHaveAttribute('aria-valuenow', '72')

  await writeFile(join(root, 'updated-fixture-limits'), '')
  await button(page, 'Обновить').click()
  await expect(weekly.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '38')
  await expect(weekly.getByText('Подписка · Plus')).toBeVisible()
  await button(nav, 'Аккаунты').click()
  await expect(profile(page, first).getByRole('progressbar')).toHaveAttribute('aria-valuenow', '38')
  await expect(profile(page, renamed).getByRole('progressbar')).toHaveCount(2)
  await app.evaluate(({ BrowserWindow }) => {
    const [window] = BrowserWindow.getAllWindows()
    window.setSize(730, 480)
    window.webContents.setZoomFactor(1.25)
  })
  for (const theme of ['dark', 'light']) {
    await button(nav, 'Настройки').click()
    await chooseOption(page, page.getByLabel('Тема интерфейса', { exact: true }), theme)
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme)
    await button(nav, 'Аккаунты').click()
    const geometry = await page.locator('.profile-card').evaluateAll(cards => cards.map(card => {
      const header = card.querySelector('header')!.getBoundingClientRect()
      const limits = card.querySelector('.profile-card__limits')!.getBoundingClientRect()
      const footer = card.querySelector('footer')!.getBoundingClientRect()
      return { headerBottom: header.bottom, limitsTop: limits.top, limitsBottom: limits.bottom, footerTop: footer.top }
    }))
    expect(geometry).toHaveLength(2)
    for (const card of geometry) {
      expect(card.limitsTop).toBeGreaterThanOrEqual(card.headerBottom)
      expect(card.footerTop).toBeGreaterThanOrEqual(card.limitsBottom)
    }
    expect(Math.abs(geometry[0].footerTop - geometry[1].footerTop)).toBeLessThanOrEqual(1)
    expect(await page.locator('.workspace').evaluate(view => view.scrollWidth <= view.clientWidth)).toBe(true)
    await page.screenshot({ path: info.outputPath(`profile-limits-${theme}.png`) })
  }
  await button(nav, 'Лимиты Codex').click()
  await expect(weekly.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '38')
})

test('shows protected chat states in logs and refreshes the snapshot after restarting a profile', async ({ fixture }, info) => {
  const { page, root } = fixture
  await saveCurrentLogin(page)
  const nav = page.getByRole('navigation')
  await button(nav, 'Копии и логи').click()
  await button(page, 'Журнал').click()
  const summary = page.locator('summary').filter({ hasText: 'Состояния чатов перед переключением' })
  await summary.click()
  await expect(page.getByText('Нет состояний, требующих внимания')).toBeVisible()
  await button(nav, 'Аккаунты').click()
  const title = 'Синтетический чат перед перезапуском'
  await writeFile(join(root, 'fixture-chat-title.txt'), title)
  await cardButton(page, first, 'Перезапустить').click()
  await expect(page.getByRole('status').filter({ hasText: `Codex перезапущен под профилем «${first}».` })).toBeVisible()
  await expectActiveProfile(page, first)

  await button(nav, 'Копии и логи').click()
  await button(page, 'Журнал').click()
  await summary.click()
  await expect(page.getByText(title, { exact: true })).toBeVisible()
  await expect(page.getByText('Был активен · Не прочитано')).toBeVisible()
  await page.screenshot({ path: info.outputPath('chat-snapshot-logs.png') })

  await button(nav, 'Настройки').click()
  await button(page, 'Чаты').click()
  await expect(summary).toHaveCount(0)
})

function profile(page: Page, displayName: string) {
  return page.locator('.profile-card').filter({ has: page.getByRole('heading', { name: displayName, exact: true }) })
}

function button(scope: Page | ReturnType<Page['getByRole']>, name: string) {
  return scope.getByRole('button', { name, exact: true })
}

function cardButton(page: Page, displayName: string, name: string) {
  return button(profile(page, displayName), name)
}

async function expectActiveProfile(page: Page, displayName: string) {
  await expect(profile(page, displayName).getByText('Активный профиль', { exact: true })).toHaveCount(1, { timeout: 15_000 })
  await expect(page.locator('.profile-card.is-active')).toHaveCount(1)
}

async function saveCurrentLogin(page: Page) {
  await button(page, 'Создать профиль').click()
  const dialog = page.getByRole('dialog')
  await dialog.getByLabel('Название профиля', { exact: true }).fill(first)
  await dialog.getByRole('radio', { name: 'Разработка', exact: true }).check()
  await button(dialog, 'Сохранить текущий вход').click()
  await button(dialog, 'Сохранить вход').click()
  await expectActiveProfile(page, first)
}

async function beginNewLogin(page: Page, displayName: string) {
  await button(page, 'Создать профиль').click()
  const dialog = page.getByRole('dialog')
  await dialog.getByLabel('Название профиля', { exact: true }).fill(displayName)
  await button(dialog, 'Далее').click()
  await button(dialog, 'Открыть Codex для входа').click()
  await expect(button(dialog, 'Я вошёл')).toBeEnabled()
}

async function addSecondLogin(fixture: Fixture) {
  const { page, authPath } = fixture
  await beginNewLogin(page, second)
  await expectMissing(authPath)
  // The external Codex sign-in is replaced by writing a known synthetic token.
  await writeFile(authPath, JSON.stringify(secondAuth))
  await button(page.getByRole('dialog'), 'Я вошёл').click()
  await expectActiveProfile(page, second)
}

async function activeMarker(fixture: Fixture): Promise<{ activeProfile: string; lastSwitchUtc: string }> {
  return JSON.parse(await readFile(join(fixture.home, '_account_profiles', 'active-profile.json'), 'utf8'))
}

async function lifecycle(fixture: Fixture): Promise<string[]> {
  return (await readFile(join(fixture.root, 'lifecycle.log'), 'utf8')).trim().split('\n')
}

async function expectStoredCredential(fixture: Fixture, name: string) {
  const directory = join(fixture.home, '_account_profiles', name)
  expect(await readdir(directory)).toContain('auth.dpapi')
  await expectMissing(join(directory, 'auth.json'))
}

async function expectMissing(path: string) {
  expect(await readdir(dirname(path))).not.toContain(basename(path))
}

function hash(auth: typeof firstAuth): string {
  return createHash('sha256').update(JSON.stringify(auth)).digest('hex')
}

async function authHash(path: string): Promise<string> {
  return createHash('sha256').update(await readFile(path)).digest('hex')
}

test('keeps switcher running after closing to tray and restores the same settings on reopen', async ({ fixture }) => {
  const { page, app, root } = fixture
  await button(page, 'Настройки').click()
  const startup = page.getByRole('switch', { name: 'Запускать при входе в Windows', exact: true })
  const loginMode = page.getByRole('combobox', { name: 'При входе в Windows', exact: true })
  const closeAction = page.getByRole('combobox', { name: 'При закрытии окна', exact: true })
  await expect(startup).not.toBeChecked()
  await expect(loginMode).toBeDisabled()
  await expect(closeAction).toHaveAttribute('value', 'quit')
  await startup.click()
  await expect(startup).toBeChecked()
  await expect(loginMode).toBeEnabled()
  await chooseOption(page, loginMode, 'tray')
  await expect(loginMode).toHaveAttribute('value', 'tray')
  await chooseOption(page, closeAction, 'tray')
  await expect(closeAction).toHaveAttribute('value', 'tray')
  await expect.poll(() => readFile(join(root, 'fixture-runtime-starts.txt'), 'utf8')).toMatch(/^\d+\r?\n$/)

  await page.getByRole('button', { name: 'Развернуть окно' }).press('Enter')
  await expect.poll(() => app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].isMaximized())).toBe(true)
  await page.getByRole('button', { name: 'Восстановить размер окна' }).press('Enter')
  await expect.poll(() => app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].isMaximized())).toBe(false)
  await page.getByRole('button', { name: 'Свернуть окно' }).click()
  await expect.poll(() => app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].isMinimized())).toBe(true)
  await app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].restore())
  await page.getByRole('button', { name: 'Закрыть окно' }).click()
  await expect.poll(() => app.windows().length).toBe(0)
  await app.evaluate(({ app }) => { app.emit('second-instance', {}, ['Svichka.exe'], '', {}) })
  const reopened = await app.firstWindow()
  await expect(button(reopened, 'Настройки')).toBeVisible()
  await button(reopened, 'Настройки').click()
  await expect(reopened.getByRole('switch', { name: 'Запускать при входе в Windows', exact: true })).toBeChecked()
  await expect(reopened.getByRole('combobox', { name: 'При входе в Windows', exact: true })).toHaveAttribute('value', 'tray')
  await expect(reopened.getByRole('combobox', { name: 'При закрытии окна', exact: true })).toHaveAttribute('value', 'tray')
  expect(await readFile(join(root, 'fixture-runtime-starts.txt'), 'utf8')).toMatch(/^\d+\r?\n$/)
})

test.describe('update from the normal app route', () => {
  test.use({ releaseFeed: true })
  test('pins an authenticated release without downloading until Update is clicked', async ({ fixture: { page, root }, downloads }) => {
    const notice = page.getByRole('region', { name: 'Уведомления' })
    await expect(notice.getByText('Вышла новая версия Svichka 99.0.1')).toBeVisible()
    await page.clock.install()
    await page.clock.fastForward(21_000)
    await expect(notice.getByText('Вышла новая версия Svichka 99.0.1')).toBeVisible()
    expect(downloads).toEqual([])
    await notice.getByRole('button', { name: 'Закрыть уведомление' }).click()
    await expect(notice).toHaveCount(0)
    await page.getByRole('button', { name: 'Настройки', exact: true }).click()
    await page.getByRole('button', { name: 'Обслуживание', exact: true }).click()
    await expect(page.getByText('Ура, доступно обновление 99.0.1')).toBeVisible()
    await expect(page.getByRole('button', { name: 'Проверить', exact: true })).toHaveCount(0)
    await page.getByRole('button', { name: 'Обновить', exact: true }).click()
    await expect.poll(async () => readFile(join(root, 'fixture-release-result.json'), 'utf8').then(text => JSON.parse(text).version).catch(() => null)).toBe('99.0.1')
    expect(downloads).toEqual(['99.0.1'])
  })
})

async function startTestReleaseFeed(root: string, downloads: string[]) {
  const version = '99.0.1'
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
  const server = createServer((request, response) => {
    if (request.url?.endsWith('/releases/latest')) { response.end(JSON.stringify(release)); return }
    if (request.url?.endsWith('/switcher-updates.json')) { response.end(JSON.stringify(envelope)); return }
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
  return { url: `http://127.0.0.1:${address.port}/`,
    close: () => new Promise<void>((resolve, reject) => server.close(error => error ? reject(error) : resolve())) }
}
