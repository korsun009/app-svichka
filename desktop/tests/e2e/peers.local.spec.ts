import { expect } from '@playwright/test'
import { createServer } from 'node:http'
import { first, saveCurrentLogin, test } from './profile-core-fixture'

test('links PCs and only switches the selected PC with its own local profile name', async ({ fixture }) => {
  const { page } = fixture
  const key = 'cas_' + 'a'.repeat(16) + '_' + 'b'.repeat(64)
  const calls: string[] = []
  const server = createServer(async (req, res) => {
    calls.push(req.method + ' ' + req.url)
    if (req.headers.authorization !== 'Bearer ' + key) { res.writeHead(401).end(); return }
    res.setHeader('content-type', 'application/json')
    if (req.url === '/v1/catalog') res.end(JSON.stringify([{ id: 'profiles.switch', write: true }]))
    else if (req.url === '/v1/profiles') res.end(JSON.stringify([{ name: 'other-id', displayName: first, credentialStatus: 'ready' }]))
    else if (req.url === '/v1/switch') {
      let body = ''
      for await (const chunk of req) body += chunk
      calls.push(body)
      res.end(JSON.stringify({ success: true }))
    } else res.writeHead(404).end()
  })
  try {
    await new Promise<void>(resolve => server.listen(0, '127.0.0.1', resolve))
    const addr = server.address()
    if (!addr || typeof addr === 'string') throw new Error('Missing fixture address')
    const button = (name: string) => page.getByRole('button', { name, exact: true })
    const dialog = page.getByRole('dialog')
    await saveCurrentLogin(page)
    await button('API').click()
    await button('Компьютеры').click()
    for (const name of ['Ноутбук', 'Стенд']) {
      await button('Добавить ПК').click()
      await dialog.getByLabel('Название ПК').fill(name)
      const endpoint = dialog.getByLabel('Адрес API', { exact: true })
      await endpoint.fill('http://192.168.10.3:8767')
      await dialog.getByLabel('Ключ API').fill(key)
      await expect(button('Сохранить')).toBeDisabled()
      await endpoint.fill('http://127.0.0.1:' + addr.port + (name === 'Стенд' ? '/other' : '/v1'))
      await button('Сохранить').click()
      await expect(dialog).toHaveCount(0)
    }
    await page.getByRole('article').filter({ hasText: 'Ноутбук' }).getByRole('button', { name: 'Проверить' }).click()
    await expect.poll(() => calls).toEqual(['GET /v1/catalog'])
    await page.getByRole('navigation').getByRole('button', { name: 'Аккаунты', exact: true }).click()
    await button('Перезапустить').click()
    await dialog.getByRole('checkbox', { name: 'Ноутбук' }).check()
    await expect(dialog.getByRole('checkbox', { name: 'Стенд' })).not.toBeChecked()
    await button('Переключить на выбранных ПК').click()
    await expect.poll(() => calls, { timeout: 15000 }).toEqual(['GET /v1/catalog', 'GET /v1/profiles', 'POST /v1/switch', '{"name":"other-id"}'])
    await page.getByRole('button', { name: /Развернуть уведомления/ }).click()
    await expect(page.getByText(`Ноутбук · Профиль «${first}» включён`)).toBeVisible()
    await page.getByRole('button', { name: /Свернуть уведомления/ }).click()
    await button('Перезапустить').click()
    await expect(dialog.getByRole('checkbox', { name: 'Ноутбук' })).not.toBeChecked()
    await dialog.getByRole('button', { name: 'Отмена' }).click()
    await button('API').click()
    await button('Компьютеры').click()
    await button('Удалить ПК «Ноутбук»').click()
    await dialog.getByRole('button', { name: 'Удалить' }).click()
    await expect(button('Удалить ПК «Ноутбук»')).toHaveCount(0)
  } finally {
    server.close()
  }
})

test('enables a pinned HTTPS listener explicitly and saves a separate companion client', async ({ fixture }) => {
  const { page } = fixture
  const button = (name: string) => page.getByRole('button', { name, exact: true })
  const availablePort = async () => {
    const probe = createServer()
    await new Promise<void>(resolve => probe.listen(0, '127.0.0.1', resolve))
    const addr = probe.address()
    await new Promise<void>(resolve => probe.close(() => resolve()))
    if (!addr || typeof addr === 'string') throw new Error('Missing fixture address')
    return String(addr.port)
  }
  await button('API').click()
  await page.getByLabel('Локальный порт').fill(await availablePort())
  await button('Сохранить').click()
  const enabled = page.getByRole('checkbox', { name: 'Включить API на этом ПК' })
  await enabled.click()
  await expect(enabled).toBeChecked()
  await button('Компьютеры').click()
  const incoming = page.locator('summary').filter({ hasText: 'Входящие подключения по HTTPS' })
  await incoming.click()
  await expect(button('Включить HTTPS')).toBeDisabled()
  const port = await availablePort()
  await page.getByLabel('Локальный IPv4').fill('127.0.0.1')
  await page.getByLabel('Порт HTTPS').fill(port)
  await button('Включить HTTPS').click()
  await expect(page.getByText('https://127.0.0.1:' + port + '/v1')).toBeVisible()
  await expect(page.locator('code').filter({ hasText: /^[0-9A-F]{64}$/ })).toBeVisible()
  await expect(incoming).toContainText('API запущен', { timeout: 20000 })
  await button('Отключить HTTPS').click()
  await expect(incoming).toContainText('API выключен')
  await button('Добавить ПК').click()
  const dialog = page.getByRole('dialog')
  await dialog.getByRole('button', { name: 'Через Linux-сервер' }).click()
  await dialog.getByLabel('Название ПК').fill('Серверный стенд')
  await dialog.getByLabel('Адрес API', { exact: true }).fill('https://fixture.invalid')
  await dialog.getByLabel('ID компьютера на сервере').fill('a'.repeat(32))
  const key = dialog.getByLabel('Ключ API')
  await key.fill('svd_' + 'b'.repeat(32) + '_' + 'x'.repeat(43))
  await expect(button('Сохранить')).toBeDisabled()
  await key.fill('svc_' + 'b'.repeat(32) + '_' + 'x'.repeat(43))
  await button('Сохранить').click()
  await expect(page.getByText('Серверный стенд', { exact: true })).toBeVisible()
  await expect(page.getByText('Через Linux-сервер · https://fixture.invalid/v1/')).toBeVisible()
})
