import { _electron as electron, expect, test } from '@playwright/test'
import { mkdir, writeFile } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

test('follows a tray switch through waiting, sending and a detailed result in a content-sized window', async ({}, info) => {
  const root = info.outputPath('switch-tray')
  await mkdir(root, { recursive: true })
  const entry = join(root, 'fixture.cjs')
  const require = createRequire(import.meta.url)
  const build = createRequire(require.resolve('electron-vite'))('esbuild').build
  await build({ entryPoints: [fileURLToPath(new URL('./fixtures/switch-notices.cjs', import.meta.url))],
    outfile: entry, format: 'cjs', platform: 'node', bundle: true, external: ['electron'] })
  const phase = join(root, 'phase')
  await writeFile(phase, 'waiting')
  const application = await electron.launch({ args: ['--user-data-dir=' + root, entry] })
  try {
    const popup = await application.firstWindow()
    await expect(popup.getByRole('heading', { name: 'Ожидание Codex' })).toBeVisible()
    await expect(popup.locator('.track i')).toBeVisible()
    const scale = () => popup.locator('.track i').evaluate(el => new DOMMatrix(getComputedStyle(el).transform).a)
    const initial = await scale()
    await expect.poll(scale).toBeLessThan(initial)
    await popup.screenshot({path: info.outputPath('windows-waiting.png')})
    await writeFile(phase, 'sending')
    await expect(popup.getByRole('heading', { name: 'Отправляем команды' })).toBeVisible()
    await expect(popup.locator('.track')).toHaveCount(0)
    await popup.screenshot({path: info.outputPath('windows-sending.png')})
    await writeFile(phase, 'incomplete')
    await expect(popup.getByRole('heading', { name: 'Проверь результат перехода' })).toBeVisible()
    const height = () => popup.evaluate(() => window.innerHeight)
    const collapsed = await height()
    await expect.poll(() => popup.evaluate(() => window.innerWidth)).toBe(300)
    await popup.getByRole('link', {name: /Результаты по чатам/}).click()
    await expect(popup.getByText('Сборка · one')).toBeVisible()
    await expect(popup.getByText('Сборка · two')).toBeVisible()
    await expect(popup.getByText(/Не удалось получить ответ от Codex/)).toBeVisible()
    await expect.poll(height).toBeGreaterThan(collapsed)
    await popup.screenshot({path: info.outputPath('windows-result.png')})
  } finally { await application.close() }
})
