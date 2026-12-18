import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { version } from '../../package.json'
import App from '../../src/renderer/src/App'
import type { BackendCommand, BackupSummary, BootstrapData, DesktopApi, ProfileSummary, UpdateState } from '../../src/shared/contracts'

const bootstrap: BootstrapData = {
  profiles: [],
  limits: [],
  runtime: { state: 'running', version: '26.800.0.0', verified: true },
  diagnostics: {
    backendVersion: '3.0.0',
    codexHome: 'C:\\Users\\test\\.codex',
    codexShells: 1,
    codexAppServers: 1,
    remoteApiConfigured: true,
    warnings: []
  },
  settings: { language: 'ru', theme: 'dark' }
}

const update: UpdateState = { supported: false, phase: 'disabled', currentVersion: '3.1.0', availableVersion: null, releaseDate: null, downloadPercent: null, announcement: null }
function setup(getData?: (command: BackendCommand, payload: unknown) => unknown, initial: BootstrapData = bootstrap) {
  const invoke = vi.fn(async (command: BackendCommand, payload?: unknown) => ({
    id: 'test', ok: true, error: null,
    data: getData?.(command, payload) ?? (command === 'bootstrap' ? initial : command.startsWith('list') || command === 'getBackups' || command === 'getLimits' ? [] : {})
  }))
  const api: DesktopApi = {
    invoke: invoke as DesktopApi['invoke'],
    exportProfiles: vi.fn(async () => ({ canceled: true })),
    importProfiles: vi.fn(async () => ({ canceled: true })),
    openCompatibilityIssues: vi.fn(async () => {}),
    saveLogs: vi.fn(async () => ({ canceled: false })),
    selectCodexHome: vi.fn(async () => null),
    updates: {
      get: vi.fn(async () => update), check: vi.fn(async () => update), start: vi.fn(async () => update),
      dismiss: vi.fn(async () => update)
    }
  }
  window.codexSwitcher = api
  render(<App />)
  return { invoke, api }
}

async function clickNav(name: string) {
  const nav = screen.getByRole('navigation')
  const button = await within(nav).findByRole('button', { name })
  await waitFor(() => expect(button).toBeEnabled())
  fireEvent.click(button)
}

function selectTab(name: string) {
  fireEvent.click(screen.getByRole('button', { name }))
}

const active: ProfileSummary = { name: 'existing', displayName: 'Fixture', active: true, hasCredentials: true, credentialStatus: 'ready' }

describe('App', () => {
  it.each([
    { language: 'ru', settings: 'Настройки', about: 'О приложении', maintenance: 'Обслуживание' },
    { language: 'en', settings: 'Settings', about: 'About', maintenance: 'Maintenance' },
    { language: 'zh', settings: '设置', about: '关于', maintenance: '维护' }
  ] as const)('uses the same product and publisher names in $language', async ({ language, settings, about, maintenance }) => {
    setup(undefined, { ...bootstrap, settings: { ...bootstrap.settings, language } })
    await clickNav(settings)
    expect(screen.getByRole('img', { name: /^Svichka ·/ })).toHaveAccessibleName(expect.stringContaining(version))
    expect(screen.getByRole('heading', { name: about })).toBeVisible()
    expect(screen.getByText('korsyn.<div>')).toBeVisible()
    expect(screen.getByText('korsyn.net')).toBeVisible()
    selectTab(maintenance)
    expect(within(screen.getByRole('main')).getByText('Svichka', { exact: true })).toBeVisible()
  })

  it('defaults to live chat monitoring and keeps sending continuation opt-in', async () => {
    const { invoke } = setup()
    await clickNav('Настройки')
    selectTab('Чаты')

    const realtime = screen.getByRole('switch', { name: 'Следить за чатами в фоне' })
    const continuation = screen.getByRole('switch', { name: /продолжать/i })
    expect(realtime).toBeChecked()
    expect(continuation).not.toBeChecked()
    fireEvent.click(realtime)
    await waitFor(() => expect(realtime).not.toBeChecked())
    expect(invoke).toHaveBeenCalledWith('setRealtimeChats', { enabled: false })
    fireEvent.click(continuation)
    await waitFor(() => expect(continuation).toBeChecked())
    expect(invoke).toHaveBeenCalledWith('setContinueActiveChats', { enabled: true })
  })

  it('shows an empty state without seeded personal profiles', async () => {
    setup()
    expect(await screen.findByText('Профилей пока нет')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Создать профиль' })).toBeEnabled()
    expect(document.querySelectorAll('.profile-card')).toHaveLength(0)
  })

  it('reports runtime independently from the selected profile and pins the compatibility popover', async () => {
    const { api } = setup(undefined, { ...bootstrap, runtime: { state: 'updating', version: '26.900.0.0', verified: false } })
    expect(await screen.findByText('Codex обновляется')).toBeInTheDocument()
    expect(screen.getByText('Профиль не выбран')).toBeInTheDocument()
    expect(document.querySelector('.runtime-card--updating.runtime-card--unverified')).not.toBeNull()

    const help = screen.getByRole('button', { name: 'Совместимость с Codex' })
    fireEvent.mouseEnter(help)
    expect(screen.getByText('Установленная версия Codex · 26.900.0.0')).toBeVisible()
    fireEvent.click(help)
    fireEvent.mouseLeave(help)
    fireEvent.click(screen.getByRole('button', { name: 'Запросить поддержку версии на GitHub' }))
    expect(api.openCompatibilityIssues).toHaveBeenCalledOnce()
  })

  it('loads backups, exports logs, and saves retention values', async () => {
    const { invoke, api } = setup(command => {
      if (command === 'getBackups') return [{ id: 'pre-switch-20260805-120000-000', kind: 'automatic', createdAt: '2026-08-05T12:00:00Z', verified: true }]
      if (command === 'listLogs') return [{ at: '2026-08-05T12:00:00Z', event: 'backup.create', result: 'success' }]
    })
    await clickNav('Копии и логи')
    expect(await screen.findByText('pre-switch-20260805-120000-000')).toBeInTheDocument()
    selectTab('Журнал')
    expect(await screen.findByText('Создание копии')).toBeInTheDocument()
    selectTab('Экспорт журнала')
    await waitFor(() => expect(api.saveLogs).toHaveBeenCalledOnce())

    await clickNav('Настройки')
    selectTab('Хранение')
    expect(screen.getByRole('spinbutton', { name: /хранить резервные/i })).toHaveValue(30)
    expect(screen.getByRole('switch', { name: /старые ручные/i })).not.toBeChecked()
    fireEvent.change(screen.getByRole('spinbutton', { name: /хранить журнал/i }), { target: { value: '0' } })
    selectTab('Сохранить')
    await waitFor(() => expect(invoke).toHaveBeenCalledWith('setRetention', { backupDays: 30, pruneManualBackups: false, logDays: 0 }))

    selectTab('Обслуживание')
    expect(screen.getByRole('button', { name: /проверить файловое хранение/i })).toBeInTheDocument()
    expect(screen.getByText('Обновления')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Проверить' })).toBeDisabled()
  })

  it('shows an actionable first-run screen when Codex Home is not found', async () => {
    setup(undefined, { ...bootstrap, diagnostics: { ...bootstrap.diagnostics, codexHome: null } })

    expect(await screen.findByText('Укажите Codex Home')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Выбрать папку' })).toBeInTheDocument()
    expect(screen.queryByText('Профилей пока нет')).not.toBeInTheDocument()
  })

  it('switches the complete interface language immediately', async () => {
    const { invoke } = setup()
    await clickNav('Настройки')

    fireEvent.click(screen.getByLabelText('Язык интерфейса'))
    fireEvent.click(screen.getByRole('option', { name: 'English' }))
    expect(await screen.findByRole('button', { name: 'Accounts' })).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Settings' })).toBeInTheDocument()
    expect(screen.getByLabelText('Interface language')).toHaveTextContent('English')
    await waitFor(() => expect(document.documentElement.lang).toBe('en'))
    expect(invoke).toHaveBeenCalledWith('setLanguage', { language: 'en' })
  })

  it('renders the five-hour and weekly limit windows independently', async () => {
    setup(command => command === 'getLimits' ? [{
      name: 'profile-1', displayName: 'Test profile', success: true,
      fiveHour: { percentLeft: 27.5, resetAt: '2026-08-07T12:30:00Z' },
      weekly: { percentLeft: 64, resetAt: '2026-08-12T08:15:00Z' },
      fetchedAt: '2026-08-07T10:00:00Z', error: null
    }] : undefined)
    await clickNav('Лимиты Codex')

    const progressbars = await screen.findAllByRole('progressbar')
    expect(progressbars).toHaveLength(2)
    expect(screen.getByText('5 часов')).toBeInTheDocument()
    expect(screen.getByText('Неделя')).toBeInTheDocument()
    expect(screen.getByText('27,5%')).toBeInTheDocument()
    expect(screen.getByText('64%')).toBeInTheDocument()
    expect(progressbars[0]).toHaveAttribute('aria-valuenow', '27.5')
    expect(progressbars[1]).toHaveAttribute('aria-valuenow', '64')
  })

  it('requires staged sign-in before committing a new profile', async () => {
    const { invoke } = setup()
    fireEvent.click(await screen.findByRole('button', { name: 'Создать профиль' }))
    const dialog = screen.getByRole('dialog')
    const title = within(dialog).getByLabelText('Название профиля')
    fireEvent.change(title, { target: { value: 'New profile' } })
    fireEvent.change(within(dialog).getByLabelText('Эмодзи Windows'), { target: { value: '🙂⭐' } })
    expect(within(dialog).getByRole('button', { name: 'Далее' })).toBeDisabled()
    fireEvent.change(within(dialog).getByLabelText('Эмодзи Windows'), { target: { value: '👩‍💻' } })
    fireEvent.click(within(dialog).getByRole('button', { name: 'Далее' }))

    expect(invoke).not.toHaveBeenCalledWith('beginProfileLogin', expect.anything())
    expect(within(screen.getByRole('dialog')).getByText(/Codex закроется/)).toBeVisible()
    fireEvent.click(screen.getByRole('button', { name: 'Открыть Codex для входа' }))
    fireEvent.click(await screen.findByRole('button', { name: 'Я вошёл' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(invoke).toHaveBeenCalledWith('beginProfileLogin', { name: undefined, displayName: 'New profile', icon: 'emoji:👩‍💻' })
    expect(invoke).toHaveBeenCalledWith('finishProfileLogin', undefined)
  })

  it('resumes a pending login without starting another and restores on cancel', async () => {
    const { invoke } = setup(undefined, { ...bootstrap, settings: { ...bootstrap.settings, pendingProfileLogin: true } })
    fireEvent.click(await screen.findByRole('button', { name: 'Завершить вход' }))
    selectTab('Отменить вход')
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(invoke).toHaveBeenCalledWith('cancelProfileLogin', undefined)
    expect(invoke.mock.calls.some(([command]) => command === 'beginProfileLogin')).toBe(false)
  })

  it('creates a profile from the current sign-in only after explicit confirmation', async () => {
    const { invoke } = setup()
    fireEvent.click(await screen.findByRole('button', { name: 'Создать профиль' }))
    fireEvent.change(screen.getByLabelText('Название профиля'), { target: { value: 'Current account' } })
    fireEvent.click(screen.getByRole('radio', { name: 'Работа' }))
    selectTab('Сохранить текущий вход')
    expect(invoke.mock.calls.some(([command]) => command === 'createProfileFromCurrentLogin')).toBe(false)
    expect(screen.getByText(/будет сохранён в новый профиль «Current account»/)).toBeVisible()
    selectTab('Сохранить вход')
    await waitFor(() => expect(invoke).toHaveBeenCalledWith('createProfileFromCurrentLogin', {
      displayName: 'Current account', icon: 'lucide:briefcase-business'
    }))
  })

  it('shows a localized caution when a profile restarts with incomplete chat continuation', async () => {
    setup(command => command === 'startProfileSwitch' ? { operationId: 'one' } : command === 'getSwitchStatus' ? { phase: 'incomplete', message: 'Internal detail', warning: 'continuationIncomplete', sent: 0, resumed: 3, unconfirmed: 1 } : undefined,
      { ...bootstrap, profiles: [active] })
    fireEvent.click(await screen.findByRole('button', { name: 'Перезапустить' }))
    const message = await screen.findByText(/Некоторые активные чаты не удалось/)
    expect(message).toHaveAttribute('role', 'status')
    expect(message).toHaveTextContent('Codex перезапущен под профилем «Fixture».')
    expect(message).toHaveTextContent('Некоторые активные чаты не удалось продолжить автоматически.')
    expect(message).toHaveTextContent('Команд принято: 0 · Продолжились сами: 3 · Требуют проверки: 1')
    expect(message).not.toHaveTextContent('Internal detail')
  })

  it('offers active restart and confirms profile deletion before invoking the bridge', async () => {
    const { invoke } = setup(undefined, { ...bootstrap, profiles: [active] })
    expect(await screen.findByRole('button', { name: 'Перезапустить' })).toBeEnabled()
    selectTab('Удалить профиль «Fixture»')
    expect(invoke.mock.calls.some(([command]) => command === 'deleteProfile')).toBe(false)
    expect(screen.getByRole('dialog')).toBeVisible()
    selectTab('Удалить')
    await waitFor(() => expect(invoke).toHaveBeenCalledWith('deleteProfile', { name: 'existing' }))
  })

  it('shows the supplied program logo', async () => {
    setup()
    await screen.findByText('Профилей пока нет')
    const stamp = screen.getByRole('img', { name: 'Svichka · Версия ' + version })
    expect(stamp.querySelector('img')).toHaveAttribute('src', expect.stringContaining('svichka-version.svg'))
    expect(stamp.closest('.page-header')).toBeTruthy()
    expect(document.querySelector('.sidebar img')).toBeNull()
  })

  it('explains an unavailable restart on the card even when that profile is active', async () => {
    setup(undefined, { ...bootstrap, profiles: [{ ...active, credentialStatus: 'expired' }] })
    const card = await screen.findByRole('article')
    expect(within(card).getByText('Активный профиль')).toBeVisible()
    expect(card.querySelector('.profile-status')).toHaveTextContent('Срок действия входа истёк')
    expect(within(card).getByRole('button', { name: 'Перезапустить' })).toBeDisabled()
  })

  it('reveals an API secret only in the one-time dialog', async () => {
    const { invoke } = setup(command => {
      if (command === 'listApiKeys') return []
      if (command === 'getApiStatus') return { enabled: false, port: 8766, endpoint: 'http://127.0.0.1:8766/v1', running: false }
      if (command === 'createApiKey') return { id: 'api-one', label: 'Dashboard', secret: 'synthetic-key', createdAt: '2026-08-05T12:00:00Z', access: 'read' }
    })
    await clickNav('API')
    selectTab('Создать ключ')
    fireEvent.change(screen.getByLabelText('Название ключа'), { target: { value: 'Dashboard' } })
    selectTab('Создать')

    expect(await screen.findByLabelText('Секретный ключ')).toHaveValue('synthetic-key')
    expect(invoke).toHaveBeenCalledWith('createApiKey', { label: 'Dashboard', access: 'read', groups: ['runtime'] })
    selectTab('Готово')
    expect(screen.queryByDisplayValue('synthetic-key')).not.toBeInTheDocument()
  })

  it('pairs the scoped companion without exposing its device key', async () => {
    setup(command => command === 'createRemoteConnection' ? {
      id: 'connection-1234567890abcdef1234567890abcdef', displayName: 'Office gateway', groups: ['runtime'], access: 'read',
      endpoint: 'https://gateway.example/health', hasToken: true, createdUtc: '2026-08-07T10:00:00Z'
    } : undefined)
    await clickNav('API')
    selectTab('Подключения')
    selectTab('Добавить подключение')
    fireEvent.change(screen.getByLabelText('Название подключения'), { target: { value: 'Office gateway' } })
    fireEvent.change(screen.getByLabelText('HTTPS-адрес сервера'), { target: { value: 'https://gateway.example' } })
    fireEvent.change(screen.getByLabelText('Ключ устройства'), { target: { value: 'svd_' + 'a'.repeat(32) + '_' + 'x'.repeat(43) } })
    selectTab('Создать')

    expect(await screen.findByText('Office gateway')).toBeInTheDocument()
    expect(screen.getByText(/Состояние и запуск Codex/)).toBeInTheDocument()
    expect(screen.queryByDisplayValue('svd_' + 'a'.repeat(32) + '_' + 'x'.repeat(43))).not.toBeInTheDocument()
  })

  it('leaves first-run setup open after canceling or rejecting a folder and reloads on a valid selection', async () => {
    let selectedHome: string | null = null
    const { invoke, api } = setup((command, payload) => {
      if (command === 'bootstrap') return { ...bootstrap, diagnostics: { ...bootstrap.diagnostics, codexHome: selectedHome } }
      if (command === 'setCodexHome') {
        const { path } = payload as { path: string }
        if (path.endsWith('invalid')) throw new Error('Invalid Codex Home')
        selectedHome = path
      }
    })
    vi.mocked(api.selectCodexHome)
      .mockResolvedValueOnce(null)
      .mockResolvedValueOnce('X:\\fixture\\invalid')
      .mockResolvedValueOnce('X:\\fixture\\.codex')

    const picker = await screen.findByRole('button', { name: 'Выбрать папку' })
    await act(async () => { fireEvent.click(picker) })
    expect(invoke.mock.calls).toEqual([['bootstrap']])
    expect(picker).toBeEnabled()

    fireEvent.click(picker)
    expect(await screen.findByRole('alert')).toHaveTextContent('Invalid Codex Home')
    expect(invoke).toHaveBeenCalledWith('setCodexHome', { path: 'X:\\fixture\\invalid' })
    expect(invoke.mock.calls.filter(([command]) => command === 'bootstrap')).toHaveLength(1)

    fireEvent.click(picker)
    expect(await screen.findByRole('button', { name: 'Создать профиль' })).toBeEnabled()
    expect(invoke).toHaveBeenCalledWith('setCodexHome', { path: 'X:\\fixture\\.codex' })
    expect(api.selectCodexHome).toHaveBeenCalledTimes(3)
  })

  it('blocks invalid retention values and persists the exact values at supported bounds', async () => {
    const { invoke } = setup()
    await clickNav('Настройки')
    selectTab('Хранение')
    const backupDays = screen.getByRole('spinbutton', { name: /хранить резервные/i })
    const logDays = screen.getByRole('spinbutton', { name: /хранить журнал/i })
    const manual = screen.getByRole('switch', { name: /старые ручные/i })
    const save = screen.getByRole('button', { name: 'Сохранить' })
    expect(save).toBeDisabled()

    fireEvent.change(backupDays, { target: { value: '365.1' } })
    expect(save).toBeDisabled()
    fireEvent.change(backupDays, { target: { value: '0' } })
    expect(manual).toBeDisabled()
    fireEvent.change(logDays, { target: { value: '-1' } })
    expect(save).toBeDisabled()
    fireEvent.submit(save.closest('form')!)
    expect(invoke.mock.calls.some(([command]) => command === 'setRetention')).toBe(false)

    fireEvent.change(logDays, { target: { value: '365' } })
    fireEvent.click(save)
    await waitFor(() => expect(invoke).toHaveBeenCalledWith('setRetention', {
      backupDays: 0, pruneManualBackups: false, logDays: 365
    }))
    await waitFor(() => expect(save).toBeDisabled())
  })

  it('confirms backup restore and deletion, prevents restore of unverified copies, and reloads state', async () => {
    let backups: BackupSummary[] = [
      { id: 'manual-fixture', kind: 'manual', verified: true, createdAt: '2026-08-05T12:00:00Z' },
      { id: 'unverified-fixture', kind: 'automatic', verified: false, createdAt: '2026-08-05T12:00:00Z' }
    ]
    const { invoke } = setup((command, payload) => {
      if (command === 'getBackups') return backups
      if (command === 'deleteBackup') backups = backups.filter(backup => backup.id !== (payload as { id: string }).id)
    })
    await clickNav('Копии и логи')
    const unverified = (await screen.findByText('unverified-fixture')).closest('article')!
    expect(within(unverified).getByRole('button', { name: 'Восстановить' })).toBeDisabled()
    const trusted = screen.getByText('manual-fixture').closest('article')!
    const restore = within(trusted).getByRole('button', { name: 'Восстановить' })
    fireEvent.click(restore)
    const dialog = within(screen.getByRole('dialog'))
    expect(dialog.getByRole('button', { name: 'Отмена' })).toHaveFocus()
    expect(invoke.mock.calls.some(([command]) => command === 'restoreBackup')).toBe(false)
    fireEvent.click(dialog.getByRole('button', { name: 'Отмена' }))
    expect(invoke.mock.calls.some(([command]) => command === 'restoreBackup')).toBe(false)
    fireEvent.click(restore)
    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Восстановить' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    expect(invoke).toHaveBeenCalledWith('restoreBackup', { id: 'manual-fixture' })
    await waitFor(() => expect(invoke.mock.calls.filter(([command]) => command === 'bootstrap')).toHaveLength(2))

    selectTab('Удалить копию «unverified-fixture»')
    expect(invoke.mock.calls.some(([command]) => command === 'deleteBackup')).toBe(false)
    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Удалить' }))
    await waitFor(() => expect(screen.queryByText('unverified-fixture')).toBeNull())
    expect(invoke).toHaveBeenCalledWith('deleteBackup', { id: 'unverified-fixture' })
    expect(screen.getByText('manual-fixture')).toBeVisible()
  })

  it('distinguishes stale limits from an account waiting for its first check and refreshes the cache', async () => {
    let refreshed = false
    const { invoke } = setup(command => {
      if (command === 'refreshLimits') refreshed = true
      if (command === 'getLimits') {
        const empty = { success: false, fiveHour: null, weekly: null, fetchedAt: null, error: null }
        return [
          { ...empty, name: 'cached', displayName: 'Cached', success: refreshed,
            planName: refreshed ? 'Plus' : 'Pro 100', fiveHour: { percentLeft: refreshed ? 72 : 12, resetAt: null },
            fetchedAt: '2026-08-07T10:00:00Z', error: refreshed ? null : 'fixture timeout' },
          { ...empty, name: 'pending', displayName: 'Pending' }
        ]
      }
    })
    await clickNav('Лимиты Codex')
    expect(await screen.findByText('Последние доступные данные')).toBeVisible()
    expect(screen.getByText('Ждём первой проверки')).toBeVisible()
    expect(screen.getByText('Pro 100')).toBeVisible()
    expect(screen.getByText('Неизвестно')).toBeVisible()
    expect(screen.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '12')
    selectTab('Обновить')
    await waitFor(() => expect(screen.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '72'))
    expect(invoke).toHaveBeenCalledWith('refreshLimits', undefined)
    expect(screen.queryByText('Последние доступные данные')).toBeNull()
    expect(screen.getByText('Plus')).toBeVisible()
  })

  it('shares weekly-only limits by profile ID and updates the cards after a manual refresh', async () => {
    const weeklyProfile = { ...active, displayName: 'Same display name' }
    const otherProfile = { ...weeklyProfile, name: 'other', active: false }
    let refreshed = false
    const weekly = () => ({
      name: weeklyProfile.name, displayName: weeklyProfile.displayName, success: true,
      fiveHour: null, weekly: { percentLeft: refreshed ? 39 : 62, resetAt: null }, fetchedAt: null, error: null
    })
    const unavailable = {
      name: otherProfile.name, displayName: otherProfile.displayName, success: false,
      fiveHour: null, weekly: null, fetchedAt: null, error: 'fixture timeout'
    }
    setup(command => {
      if (command === 'refreshLimits') refreshed = true
      if (command === 'getLimits' || command === 'refreshLimits') return [weekly(), unavailable]
    }, { ...bootstrap, profiles: [weeklyProfile, otherProfile], limits: [weekly(), unavailable] })

    const accounts = await screen.findAllByRole('article')
    expect(within(accounts[0]).getByRole('progressbar')).toHaveAttribute('aria-valuenow', '62')
    expect(within(accounts[1]).queryByRole('progressbar')).toBeNull()
    await clickNav('Лимиты Codex')
    expect(screen.queryByText('5 часов')).toBeNull()
    expect(screen.getByText('Не удалось получить лимиты')).toBeVisible()
    selectTab('Обновить')
    await waitFor(() => expect(screen.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '39'))
    await clickNav('Аккаунты')
    expect(screen.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '39')
  })

  it('shows an exhausted window and distinguishes partial metadata from absent windows', async () => {
    setup(command => command === 'getLimits' ? [{
      name: active.name, displayName: active.displayName, success: true,
      fiveHour: { percentLeft: null, resetAt: '2026-08-07T12:30:00Z' },
      weekly: { percentLeft: 0, resetAt: null }, fetchedAt: null, error: null
    }] : undefined, { ...bootstrap, profiles: [active] })
    await clickNav('Лимиты Codex')
    const meters = await screen.findAllByRole('progressbar')
    expect(meters).toHaveLength(1)
    expect(meters[0]).toHaveAttribute('aria-valuenow', '0')
    expect(screen.getByText('5 часов')).toBeVisible()
    expect(screen.getByText('Остаток неизвестен')).toBeVisible()
  })

  it('renders and refreshes saved chat states in logs with a language-specific empty state', async () => {
    let title: string | null = null
    function settings() {
      return {
        ...bootstrap.settings,
        chatSnapshot: title ? {
          capturedAt: '2026-11-30T09:00:00Z',
          chats: [{ id: 'fixture-chat', title, status: 'active', unread: true, activeFlags: [], turnStatus: null, error: null, continuation: 'sent' }]
        } : null
      }
    }
    const { invoke } = setup(command => command === 'getSettings' ? settings() : undefined)
    await clickNav('Копии и логи')
    expect(invoke).not.toHaveBeenCalledWith('getSettings')
    selectTab('Журнал')
    const summary = await screen.findByText('Состояния чатов перед переключением')
    fireEvent.click(summary)
    expect(screen.getByText('Нет состояний, требующих внимания')).toBeVisible()
    title = 'Чат после переключения'
    selectTab('Обновить')
    expect(await screen.findByText(title)).toBeVisible()
    expect(screen.getByText('Был активен · Не прочитано')).toBeVisible()
    expect(screen.getByText('Команда продолжения отправлена')).toBeVisible()
    await clickNav('Настройки')
    selectTab('Чаты')
    expect(screen.queryByText(/Состояния чатов перед переключением/)).toBeNull()
    expect(screen.getByRole('switch', { name: /продолжать/i })).toBeInTheDocument()
  })

  it('revokes a control key only after confirmation and reloads the API status', async () => {
    let revoked = false
    const { invoke } = setup(command => {
      if (command === 'deleteApiKey') revoked = true
      if (command === 'listApiKeys') return revoked ? [] : [
        { id: 'fixture-key', label: 'Dashboard control', createdAt: '2026-08-05T12:00:00Z', access: 'control' }
      ]
      if (command === 'getApiStatus') return { enabled: false, port: 8766, endpoint: 'http://127.0.0.1:8766/v1', running: !revoked }
    })
    await clickNav('API')
    fireEvent.click(await screen.findByRole('button', { name: 'Отозвать ключ «Dashboard control»' }))
    expect(invoke.mock.calls.some(([command]) => command === 'deleteApiKey')).toBe(false)
    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Отозвать ключ' }))
    await waitFor(() => expect(screen.queryByText('Dashboard control')).toBeNull())
    expect(invoke).toHaveBeenCalledWith('deleteApiKey', { id: 'fixture-key' })
    expect(invoke.mock.calls.filter(([command]) => command === 'getApiStatus')).toHaveLength(2)
  })

})

it('runs image requests under the selected account and keeps a separate model', async () => {
  const name = 'profile-test'
  const model = 'gpt-image-2.5-flare'
  const { invoke } = setup(command => command === 'getStudio' ? {
    profiles: [{name,displayName:'Test',ready:true,image:true,search:false,audio:false,model}],
    models:[model], selection:{image:name,search:'',audio:''}
  } : command === 'runStudio' ? {text:'',image:'iVBORw0KGgo='} : undefined)
  await clickNav('Инструменты')
  fireEvent.click(await screen.findByRole('button',{name:'Изображения'}))
  fireEvent.change(await screen.findByLabelText('Запрос'),{target:{value:'Ocean'}})
  fireEvent.click(screen.getByRole('button',{name:'Создать'}))
  await screen.findByRole('img',{name:'Результат'})
  expect(invoke).toHaveBeenCalledWith('runStudio', {name,kind:'image',prompt:'Ocean',model})
  const pasted = new File(['abc'],'ocean.png',{type:'image/png'})
  fireEvent.paste(screen.getByLabelText('Запрос'),{clipboardData:{files:[pasted]}})
  expect(await screen.findByText('ocean.png')).toBeVisible()
  expect(invoke.mock.calls.filter(([key])=>key==='runStudio')).toHaveLength(1)
  fireEvent.click(screen.getByRole('button',{name:'Изменить'}))
  await waitFor(()=>expect(invoke).toHaveBeenCalledWith('runStudio',{
    name,kind:'image',prompt:'Ocean',model,mime:'image/png',file:'YWJj'
  }))
  expect(invoke.mock.calls.some(([key]) => key === 'switchProfile')).toBe(false)
})
