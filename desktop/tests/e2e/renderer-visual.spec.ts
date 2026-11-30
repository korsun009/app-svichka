import { _electron as electron, expect, test, type ElectronApplication, type Page } from '@playwright/test'
import { createRequire } from 'node:module'
import { resolve } from 'node:path'
import { mkdir } from 'node:fs/promises'

const require = createRequire(import.meta.url)

test('visually exercises the renderer in a sandboxed Electron test window', async () => {
  test.skip(process.env.CODEX_SWITCHER_VISUAL !== '1', 'Set CODEX_SWITCHER_VISUAL=1 and build the renderer first')
  test.setTimeout(120_000)
  const userData = test.info().outputPath('electron')
  await mkdir(userData, { recursive: true })
  const app = await electron.launch({
    executablePath: require('electron'),
    args: [resolve('tests/manual/visual-main.cjs')],
    env: { ...process.env, CODEX_SWITCHER_VISUAL_USER_DATA: userData }
  })
  try {
    const page = await app.firstWindow()
    const errors: string[] = []
    page.on('pageerror', error => errors.push(error.message))
    page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
    await expect(page.getByRole('heading', { name: 'Аккаунты Codex' })).toBeVisible()

    for (const theme of ['dark', 'light'] as const) {
      await navigate(page, 'Настройки')
      await button(page, 'Интерфейс').click()
      await page.getByLabel('Тема интерфейса').selectOption(theme)
      await expect(page.locator('html')).toHaveAttribute('data-theme', theme)
      for (const size of [[900, 560], [730, 480]] as const) {
        await resize(app, size[0], size[1])
        const prefix = theme + '-' + size.join('x')
        await exercise(page, prefix)
      }
    }
    expect(errors).toEqual([])
  } finally {
    await app.close()
  }
})

async function resize(app: ElectronApplication, width: number, height: number) {
  await app.evaluate(({ BrowserWindow }, bounds) => {
    BrowserWindow.getAllWindows()[0].setSize(bounds.width, bounds.height)
  }, { width, height })
  await expect.poll(() => app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].getSize())).toEqual([width, height])
}

function navigate(page: Page, name: string) {
  return page.getByRole('navigation').getByRole('button', { name, exact: true }).click()
}

function button(page: Page, name: string) { return page.getByRole('button', { name, exact: true }) }

async function exercise(page: Page, prefix: string) {
  async function capture(name: string) {
    const geometry = await page.evaluate(() => {
      const workspace = document.querySelector('.workspace')!
      const dialog = document.querySelector('dialog[open]')
      return { page: document.body.scrollWidth - innerWidth, workspace: workspace.scrollWidth - workspace.clientWidth,
        dialog: dialog ? dialog.scrollWidth - dialog.clientWidth : 0 }
    })
    expect(geometry.page, name).toBeLessThanOrEqual(0)
    expect(geometry.workspace, name).toBeLessThanOrEqual(1)
    expect(geometry.dialog, name).toBeLessThanOrEqual(1)
    await page.screenshot({ path: test.info().outputPath(prefix + '-' + name + '.png'), animations: 'disabled' })
  }

  await navigate(page, 'Аккаунты')
  await capture('01-profiles')
  await button(page, 'Создать профиль').focus()
  await page.keyboard.press('Tab')
  await expect(page.getByRole('img', { name: 'Готов к переключению' }).first()).toBeFocused()
  await expect(page.locator('.credential-hint').first()).toBeVisible()
  await capture('01a-credential-focus')
  await button(page, 'Перезапустить').click()
  await expect(page.getByText(/Некоторые активные чаты не удалось/)).toBeVisible()
  await capture('01a-switch-caution')
  await button(page, 'Закрыть уведомление').click()
  await button(page, 'Совместимость с Codex').hover()
  await expect(page.getByText('Установленная версия Codex · 26.1127.5311.0')).toBeVisible()
  await button(page, 'Совместимость с Codex').click()
  await page.mouse.move(390, 90)
  await expect(page.getByText('Установленная версия Codex · 26.1127.5311.0')).toBeVisible()
  await capture('02-compatibility')
  await page.keyboard.press('Escape')
  await expect(page.getByText('Установленная версия Codex · 26.1127.5311.0')).not.toBeVisible()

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
  await button(page, 'Подключения').click()
  await expect(page.getByText('Внутренний шлюз')).toBeVisible()
  await capture('12-integrations')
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
  await button(page, 'Журнал').click()
  await expect(page.getByText('Переключение профиля')).toBeVisible()
  await capture('16-log')
  await page.locator('summary').filter({ hasText: 'Состояния чатов перед переключением' }).click()
  await capture('16b-chat-snapshot')
  await button(page, 'Что хранится в журнале').click()
  await capture('16a-log-help')
  await page.keyboard.press('Escape')

  await navigate(page, 'Настройки')
  await capture('17-appearance')
  await button(page, 'Чаты').click()
  await capture('18-chats')
  await button(page, 'Хранение').click()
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
  await button(page, 'Обслуживание').click()
  await expect(button(page, 'Обновить')).toBeVisible()
  await capture('21-maintenance')
}

test('stacks switch progress and superseded operations in the minimum Electron window', async () => {
  test.skip(process.env.CODEX_SWITCHER_VISUAL !== '1', 'Requires the built renderer')
  const userData = test.info().outputPath('electron')
  await mkdir(userData, { recursive: true })
  const app = await electron.launch({
    executablePath: require('electron'),
    args: [resolve('tests/manual/visual-main.cjs')],
    env: { ...process.env, CODEX_SWITCHER_VISUAL_USER_DATA: userData, CODEX_SWITCHER_VISUAL_STACK: '1' }
  })
  try {
    const page = await app.firstWindow()
    await resize(app, 730, 480)
    const stack = page.getByRole('region', { name: 'Уведомления' })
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
    await page.screenshot({ path: test.info().outputPath('collapsed-countdown.png'), animations: 'disabled' })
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
    await page.screenshot({ path: test.info().outputPath('expanded-scroll.png'), animations: 'disabled' })
    await stack.getByRole('button', { name: /Свернуть уведомления/ }).click()
    await expect(stack).toHaveAttribute('data-expanded', 'false')
    await navigate(page, 'Настройки')
    await expect(stack.getByText(/Отправляем сообщения в чаты/)).toBeVisible({ timeout: 8000 })
    await expect(stack.getByText(/Переключение и продолжение чатов завершены/)).toBeVisible()
    await expect(stack.getByRole('button', { name: 'Закрыть уведомление' })).toHaveCount(1)
  } finally {
    await app.close()
  }
})
