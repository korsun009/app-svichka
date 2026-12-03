import { chooseOption } from './choose-option'
import { _electron as electron, expect, test, type ElectronApplication, type Locator, type Page } from '@playwright/test'
import { createRequire } from 'node:module'
import { resolve } from 'node:path'
import { mkdir } from 'node:fs/promises'

const require = createRequire(import.meta.url)
const screenshots = process.env.CODEX_SWITCHER_VISUAL_SCREENSHOTS
test.skip(process.env.CODEX_SWITCHER_VISUAL !== '1', 'Set CODEX_SWITCHER_VISUAL=1 and build the renderer first')

async function launchVisualWindow(stack = false, welcome = '', theme = 'dark') {
  const userData = test.info().outputPath('electron')
  await mkdir(userData, { recursive: true })
  if (screenshots) await mkdir(screenshots, { recursive: true })
  return electron.launch({
    executablePath: require('electron'),
    args: [resolve('tests/manual/visual-main.cjs')],
    env: { ...process.env, CODEX_SWITCHER_VISUAL_USER_DATA: userData, CODEX_SWITCHER_VISUAL_STACK: stack ? '1' : '0',
      SVICHKA_VISUAL_WELCOME: welcome, SVICHKA_VISUAL_THEME: theme }
  })
}

async function closeVisualWindow(electronApp: ElectronApplication) {
  // This fixture has no persisted state. Exit its main process after the IPC reply.
  await Promise.all([
    electronApp.waitForEvent('close', { timeout: 12_000 }),
    electronApp.evaluate(({ app }) => { setImmediate(() => app.exit(0)) })
  ])
}

for (const theme of ['dark', 'light'] as const) {
  for (const [width, height] of [[900, 560], [730, 480]] as const) {
    for (const welcome of ['first', 'upgrade'] as const) {
      test(`welcome ${welcome} in ${theme} at ${width}x${height}`, async () => {
        const app = await launchVisualWindow(false, welcome, theme)
        try {
          const page = await app.firstWindow()
          await resize(app, width, height)
          const dialog = page.getByRole('dialog')
          await expect(dialog.getByRole('heading', { name: welcome === 'first' ? 'Привет! Это Свичка' : /^Что нового в Свичке/ })).toBeVisible()
          await expect(page.locator('html')).toHaveAttribute('data-theme', theme)
          await screenshot(page, `${theme}-${width}x${height}-welcome-${welcome}`)
          await dialog.getByRole('button', { name: 'Открыть' }).click()
          await expect(dialog).toHaveCount(0)
          await page.reload()
          await expect(page.getByRole('heading', { name: 'Аккаунты Codex', exact: true })).toBeVisible()
          await expect(dialog).toHaveCount(0)
        } finally {
          await closeVisualWindow(app)
        }
      })
    }
    test(`all pages, dialogs and settings in ${theme} at ${width}x${height}`, async () => {
      test.setTimeout(120_000)
      const app = await launchVisualWindow()
      try {
        const page = await app.firstWindow()
        const errors: string[] = []
        page.on('pageerror', error => errors.push(error.message))
        page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
        await expect(page.getByRole('heading', { name: 'Аккаунты Codex', exact: true })).toBeVisible()
        await resize(app, width, height)
        await navigate(page, 'Настройки')
        await section(page, 'Настройки', 'Интерфейс')
        const themePicker = page.getByRole('combobox', { name: 'Тема интерфейса', exact: true })
        await chooseOption(page, themePicker, 'system')
        for (const colorScheme of ['light', 'dark'] as const) {
          await page.emulateMedia({ colorScheme })
          await expect(page.locator('html')).toHaveAttribute('data-theme', colorScheme)
        }
        await chooseOption(page, themePicker, theme)
        await expect(themePicker).toHaveAttribute('value', theme)
        await page.emulateMedia({ colorScheme: theme === 'dark' ? 'light' : 'dark' })
        await expect(page.locator('html')).toHaveAttribute('data-theme', theme)
        await exercise(page, `${theme}-${width}x${height}`)
        expect(errors).toEqual([])
      } finally {
        await closeVisualWindow(app)
      }
    })
  }
}

async function resize(app: ElectronApplication, width: number, height: number) {
  await app.evaluate(({ BrowserWindow }, bounds) => {
    BrowserWindow.getAllWindows()[0].setSize(bounds.width, bounds.height)
  }, { width, height })
  await expect.poll(() => app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].getSize())).toEqual([width, height])
}

async function navigate(page: Page, name: string) {
  const link = page.getByRole('navigation').getByRole('button', { name, exact: true })
  await link.click()
  await expect(link).toHaveAttribute('aria-current', 'page')
}

async function section(page: Page, group: string, name: string) {
  const tab = page.getByRole('group', { name: group, exact: true }).getByRole('button', { name, exact: true })
  await tab.click()
  await expect(tab).toHaveAttribute('aria-pressed', 'true')
}

function button(page: Page, name: string) { return page.getByRole('button', { name, exact: true }) }

async function screenshot(page: Page, name: string) {
  const filename = name + '.png'
  await page.screenshot({ path: screenshots ? resolve(screenshots, filename) : test.info().outputPath(filename), animations: 'disabled' })
}

async function verifyArtwork(element: Locator, property: 'backgroundImage' | 'maskImage', pseudo?: string) {
  const loaded = await element.evaluate(async (node, { property, pseudo }) => {
    const imageStyle = getComputedStyle(node, pseudo)[property]
    const url = /^url\("(.*)"\)$/.exec(imageStyle)?.[1]
    if (!url) return false
    const image = new Image()
    image.src = url
    await image.decode()
    return image.naturalWidth > 0 && image.naturalHeight > 0
  }, { property, pseudo })
  expect(loaded, 'Expected visible artwork in ' + property).toBe(true)
}

async function dismissResetNotice(page: Page) {
  const notice = page.locator('.notification-card').filter({ hasText: 'Новый сброс лимитов' })
  await expect(notice).toBeVisible()
  await notice.getByRole('button', { name: 'Закрыть уведомление' }).click()
  await expect(notice).toHaveCount(0)
}

async function exercise(page: Page, prefix: string) {
  async function capture(name: string) {
    const geometry = await page.evaluate(() => {
      const workspace = document.querySelector('.workspace')!
      const dialog = document.querySelector('dialog[open]')
      const header = document.querySelector('.page-header')!
      const mark = header.querySelector('.version-stamp')!.getBoundingClientRect()
      const collided = Array.from(header.querySelectorAll('h1,button')).some(node => {
        const rect = node.getBoundingClientRect()
        return rect.right > mark.left + 4 && rect.left < mark.right && rect.bottom > mark.top && rect.top < mark.bottom
      })
      return { stampOverhang: header.getBoundingClientRect().top - mark.top, collided, misplacedTabs: Array.from(document.querySelectorAll('.segmented')).some(node => !header.contains(node)),
        page: document.body.scrollWidth - innerWidth, workspace: workspace.scrollWidth - workspace.clientWidth,
        dialog: dialog ? dialog.scrollWidth - dialog.clientWidth : 0 }
    })
    expect(geometry.stampOverhang, name).toBeGreaterThanOrEqual(0)
    expect(geometry.collided, name).toBe(false)
    expect(geometry.misplacedTabs, name).toBe(false)
    expect(geometry.page, name).toBeLessThanOrEqual(0)
    expect(geometry.workspace, name).toBeLessThanOrEqual(1)
    expect(geometry.dialog, name).toBeLessThanOrEqual(1)
    await screenshot(page, prefix + '-' + name)
  }

  await navigate(page, 'Аккаунты')
  await expect(page.getByRole('main').getByRole('article')).toHaveCount(4)
  await expect(page.getByRole('progressbar')).toHaveCount(5)
  const stamp = page.getByRole('img', { name: /^Svichka · Версия / })
  await expect(stamp).toBeInViewport()
  await stamp.locator('img').evaluate(node => (node as HTMLImageElement).decode())
  await verifyArtwork(page.locator('.page-header'), 'backgroundImage')
  await capture('00-reset-notice')
  await dismissResetNotice(page)
  await capture('01-profiles')
  const bounds = (await page.locator('.page-header').boundingBox())!
  const stampBounds = (await stamp.boundingBox())!
  // The paths in the owner-supplied SVG run from x=78..1176 and y=50..1200 in its 1254-square viewBox.
  const visibleRightInset = bounds.x + bounds.width - (stampBounds.x + stampBounds.width * 1176 / 1254)
  const visibleAbove = bounds.y - (stampBounds.y + stampBounds.height * 50 / 1254)
  const visibleBelow = stampBounds.y + stampBounds.height * 1200 / 1254 - (bounds.y + bounds.height)
  expect(visibleRightInset).toBeGreaterThan(22)
  expect(visibleRightInset).toBeLessThan(34)
  expect(visibleAbove).toBeGreaterThan(6)
  expect(Math.abs(visibleBelow - visibleAbove)).toBeLessThan(2)
  const viewport = await page.evaluate(() => ({ width: innerWidth, height: innerHeight }))
  const clip = { x: Math.max(0, bounds.x - 29), y: Math.max(0, bounds.y - 33),
    width: Math.min(viewport.width - Math.max(0, bounds.x - 29), bounds.width + 54), height: bounds.height + 70 }
  const headerFile = prefix + '-01-header-reference.png'
  await page.screenshot({ clip, path: screenshots ? resolve(screenshots, headerFile) : test.info().outputPath(headerFile) })

  await button(page, 'Создать профиль').focus()
  await page.keyboard.press('Tab')
  await expect(page.getByRole('img', { name: 'Готов к переключению' }).first()).toBeFocused()
  await expect(page.locator('.credential-hint').first()).toBeVisible()
  await capture('01a-credential-focus')
  await button(page, 'Перезапустить').click()
  await expect(page.getByText(/Некоторые активные чаты не удалось/)).toBeVisible()
  await capture('01a-switch-caution')
  await button(page, 'Закрыть уведомление').click()
  const compatibility = button(page, 'Совместимость с Codex')
  const version = page.getByText('Установленная версия Codex · 26.1127.5311.0')
  await expect(async () => {
    await compatibility.hover()
    await expect(version).toBeVisible({ timeout: 500 })
  }).toPass({ timeout: 8_000 })
  await compatibility.click()
  await page.mouse.move(390, 90)
  await expect(version).toBeVisible()
  await capture('02-compatibility')
  await page.keyboard.press('Escape')
  await expect(version).not.toBeVisible()

  await button(page, 'Создать профиль').click()
  await expect(page.getByLabel('Название профиля')).toBeFocused()
  await page.getByLabel('Название профиля').fill('Новый профиль')
  await page.getByRole('radio', { name: 'Разработка', exact: true }).check()
  await capture('03-wizard-icons')
  await button(page, 'Сохранить текущий вход').click()
  await capture('03a-wizard-current-sign-in')
  await button(page, 'Назад').click()
  await button(page, 'Далее').click()
  await capture('04-wizard-confirm')
  await button(page, 'Открыть Codex для входа').click()
  await expect(button(page, 'Я вошёл')).toBeVisible()
  await capture('05-wizard-pending')
  await button(page, 'Отменить вход').click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await button(page, 'Закрыть уведомление').click()

  await button(page, 'Настройки профиля «Личный Codex»').click()
  await capture('06-edit-profile')
  await button(page, 'Поменять вход').click()
  await capture('06a-change-login')
  await button(page, 'Назад').click()
  await button(page, 'Сохранить вход').click()
  await capture('06b-capture-sign-in')
  await button(page, 'Назад').click()
  await button(page, 'Отмена').click()
  await button(page, 'Удалить профиль «Личный Codex»').click()
  await capture('07-deletion-confirmation')
  await button(page, 'Отмена').click()

  await navigate(page, 'Лимиты Codex')
  await expect(page.getByRole('progressbar')).toHaveCount(5)
  await capture('08-limits')
  await section(page, 'Лимиты Codex', 'Сбросы')
  await expect(page.getByText('Ожидается выдача дополнительного сброса.', { exact: false })).toBeVisible()
  await capture('08a-current-resets')
  await section(page, 'Сбросы', 'История')
  await expect(page.getByText(/^Получен ·/)).toBeVisible()
  await capture('08b-reset-history')

  await navigate(page, 'API')
  await expect(page.getByText('Статус в домашней панели')).toBeVisible()
  await capture('09-api')
  await page.getByText('Как подключиться').click()
  await capture('10-api-connect')
  await button(page, 'Создать ключ').click()
  await capture('11-api-create-key')
  await page.getByLabel('Название ключа').fill('Ключ для проверки интерфейса')
  await button(page, 'Создать').click()
  await expect(page.getByLabel('Секретный ключ')).toHaveValue('fixture-only-key')
  await capture('11a-api-key-reveal')
  await button(page, 'Готово').click()
  await expect(page.getByLabel('Секретный ключ')).not.toBeVisible()
  await button(page, 'Отозвать ключ «Ключ для проверки интерфейса»').click()
  await capture('11b-api-key-revoke')
  await button(page, 'Отозвать ключ').click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await button(page, 'Закрыть уведомление').click()
  await section(page, 'Управление через API', 'Подключения')
  await expect(page.getByText('Внутренний шлюз')).toBeVisible()
  await capture('12-integrations')
  await page.getByText('Как подключить Linux-сервер', { exact: true }).click()
  await capture('12a-integration-help')
  await button(page, 'Добавить подключение').click()
  await capture('13-integration-create')
  await button(page, 'Отмена').click()

  await navigate(page, 'Копии и логи')
  await expect(page.getByText('Ручная копия')).toBeVisible()
  await capture('14-backups')
  await button(page, 'Зачем нужны копии').click()
  await capture('15-backups-help')
  await page.keyboard.press('Escape')
  await page.getByRole('button', { name: 'Восстановить', exact: true }).first().click()
  await capture('15a-restore-backup')
  await button(page, 'Отмена').click()
  await button(page, 'Удалить копию «manual-20261129-121400-421»').click()
  await capture('15b-delete-backup')
  await button(page, 'Отмена').click()
  await section(page, 'Разделы архива', 'Журнал')
  await expect(page.getByText('Переключение профиля')).toBeVisible()
  await capture('16-log')
  await page.locator('summary').filter({ hasText: 'Состояния чатов перед переключением' }).click()
  await capture('16b-chat-snapshot')
  await button(page, 'Что хранится в журнале').click()
  await capture('16a-log-help')
  await page.keyboard.press('Escape')

  await navigate(page, 'Настройки')
  await section(page, 'Настройки', 'Интерфейс')
  await expect(page.getByRole('heading', { name: 'Запуск и закрытие', exact: true })).toBeVisible()
  await capture('17-appearance')
  await page.getByRole('combobox', { name: 'Тема интерфейса', exact: true }).click()
  await expect(page.getByRole('listbox')).toBeInViewport()
  await capture('17b-theme-dropdown')
  await page.keyboard.press('Escape')
  const publisher = page.locator('.publisher-mark')
  await publisher.scrollIntoViewIfNeeded()
  await expect(publisher).toBeInViewport()
  await verifyArtwork(publisher, 'maskImage')
  await capture('17a-publisher')
  const startAtLogin = page.getByRole('switch', { name: 'Запускать при входе в Windows' })
  const loginMode = page.getByRole('combobox', { name: 'При входе в Windows', exact: true })
  await expect(loginMode).toBeDisabled()
  await startAtLogin.click()
  await expect(loginMode).toBeEnabled()
  await chooseOption(page, loginMode, 'tray')
  await expect(loginMode).toHaveAttribute('value', 'tray')
  await startAtLogin.click()
  await section(page, 'Настройки', 'Чаты')
  const continueChats = page.getByRole('switch', { name: 'Продолжать активные чаты после переключения' })
  await expect(continueChats).not.toBeChecked()
  await continueChats.press('Space')
  await expect(continueChats).toBeChecked()
  await continueChats.press('Space')
  await expect(continueChats).not.toBeChecked()
  await capture('18-chats')
  await section(page, 'Настройки', 'Хранение')
  await expect(page.getByRole('spinbutton', { name: 'Хранить резервные копии' })).toHaveValue('30')
  await capture('19-storage')
  await button(page, 'Экспорт профилей').click()
  await capture('20-transfer')
  await page.getByRole('checkbox', { name: 'Личный Codex', exact: true }).check()
  await button(page, 'Далее').click()
  await capture('20a-export-password')
  await button(page, 'Отмена').click()
  await button(page, 'Импорт профилей').click()
  await capture('20b-import-password')
  await button(page, 'Отмена').click()
  await section(page, 'Настройки', 'Уведомления Windows')
  await capture('20c-windows-notifications')
  await section(page, 'Настройки', 'Обслуживание')
  await expect(page.getByRole('heading', { name: 'Диагностика Codex' })).toBeVisible()
  await expect(button(page, 'Обновить')).toBeVisible()
  await capture('21-maintenance')
  await button(page, 'Что нового').click()
  await expect(page.getByRole('dialog')).toBeVisible()
  await capture('21a-release-notes')
  await page.keyboard.press('Escape')
}

test('stacks switch progress and superseded operations in the minimum Electron window', async () => {
  const app = await launchVisualWindow(true)
  try {
    const page = await app.firstWindow()
    await resize(app, 730, 480)
    const stack = page.getByRole('region', { name: 'Уведомления' })
    await dismissResetNotice(page)
    const restart = button(page, 'Перезапустить')
    // Each accepted switch produces its own card while the previous ticket is reconciled.
    for (let i = 0; i < 8; i++) {
      await restart.click()
      await expect(stack.locator('.notification-row')).toHaveCount(i + 1)
      await expect(stack.getByRole('progressbar')).toBeVisible()
    }
    await expect(restart).toBeEnabled()
    await expect(button(page, 'Создать профиль')).toBeDisabled()
    await page.evaluate(async () => { await Promise.all(document.querySelector('.notification-stack')!.getAnimations({ subtree: true }).map(animation => animation.finished.catch(() => {}))) })
    await screenshot(page, 'dark-730x480-collapsed-countdown')
    const edges = stack.locator('.notification-edges')
    const bounds = (await edges.boundingBox())!
    await edges.click({ position: { x: bounds.width / 2, y: 2 } })
    await expect(stack).toHaveAttribute('data-expanded', 'true')
    await expect(stack.getByText(/заменено новым переключением/)).toHaveCount(7)
    const frame = stack.locator('.notification-frame')
    await expect(frame).toHaveAttribute('data-fade-bottom', 'true')
    const list = stack.locator('.notification-scroll')
    await list.hover()
    await expect.poll(async () => {
      await page.mouse.wheel(0, 800)
      return frame.getAttribute('data-fade-bottom')
    }).toBe('false')
    await expect(frame).toHaveAttribute('data-fade-top', 'true')
    await screenshot(page, 'dark-730x480-expanded-scroll')
    await stack.getByRole('button', { name: /Свернуть уведомления/ }).press('Enter')
    await expect(stack).toHaveAttribute('data-expanded', 'false')
    await navigate(page, 'Настройки')
    await app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].webContents.send('visual:switch-phase', 'sending'))
    await expect(stack.getByText(/Отправляем сообщения в чаты/)).toBeVisible()
    await app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].webContents.send('visual:switch-phase', 'complete'))
    await expect(stack.getByText(/Переключение и продолжение чатов завершены/)).toBeVisible()
    await expect(stack.getByRole('button', { name: 'Закрыть уведомление' })).toHaveCount(1)
  } finally {
    await closeVisualWindow(app)
  }
})
