import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import App from '../../src/renderer/src/App'
import type { BackendCommand, BootstrapData, DesktopApi, ProfileSummary, UpdateState } from '../../src/shared/contracts'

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

const update: UpdateState = { supported: false, phase: 'disabled', currentVersion: '3.0.0', availableVersion: null, releaseDate: null, downloadPercent: null }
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
      get: vi.fn(async () => update), check: vi.fn(async () => update), download: vi.fn(async () => update),
      install: vi.fn(async () => {}), openRelease: vi.fn(async () => {})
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
    { language: 'ru', settings: 'Настройки', about: 'О приложении' },
    { language: 'en', settings: 'Settings', about: 'About' },
    { language: 'zh', settings: '设置', about: '关于' }
  ] as const)('shows the same publisher in $language settings', async ({ language, settings, about }) => {
    setup(undefined, { ...bootstrap, settings: { ...bootstrap.settings, language } })
    await clickNav(settings)
    expect(screen.getByRole('heading', { name: about })).toBeVisible()
    expect(screen.getByText('korsyn.<div>')).toBeVisible()
    expect(screen.getByText('korsyn.net')).toBeVisible()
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

    fireEvent.change(screen.getByLabelText('Язык интерфейса'), { target: { value: 'en' } })
    expect(await screen.findByRole('button', { name: 'Accounts' })).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Settings' })).toBeInTheDocument()
    expect(screen.getByLabelText('Interface language')).toHaveValue('en')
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
    const logo = screen.getByRole('img', { name: 'Codex Account Switcher' })
    expect(logo).toHaveAttribute('src', expect.stringMatching(/logo/i))
  })

  it('reveals an API secret only in the one-time dialog', async () => {
    const { invoke } = setup(command => {
      if (command === 'listApiKeys') return []
      if (command === 'getApiStatus') return { endpoint: 'http://127.0.0.1:8766/v1', running: false }
      if (command === 'createApiKey') return { id: 'api-one', label: 'Dashboard', secret: 'synthetic-key', createdAt: '2026-08-05T12:00:00Z', access: 'read' }
    })
    await clickNav('API')
    selectTab('Создать ключ')
    fireEvent.change(screen.getByLabelText('Название ключа'), { target: { value: 'Dashboard' } })
    selectTab('Создать')

    expect(await screen.findByLabelText('Секретный ключ')).toHaveValue('synthetic-key')
    expect(invoke).toHaveBeenCalledWith('createApiKey', { label: 'Dashboard', access: 'read' })
    selectTab('Готово')
    expect(screen.queryByDisplayValue('synthetic-key')).not.toBeInTheDocument()
  })

  it('preserves integrations without exposing their tokens', async () => {
    setup(command => command === 'createRemoteConnection' ? {
      id: 'connection-1234567890abcdef1234567890abcdef', displayName: 'Office gateway', type: 'telegram',
      endpoint: 'https://gateway.example/health', hasToken: true, createdUtc: '2026-08-07T10:00:00Z'
    } : undefined)
    await clickNav('API')
    selectTab('Подключения')
    selectTab('Добавить подключение')
    fireEvent.change(screen.getByLabelText('Название подключения'), { target: { value: 'Office gateway' } })
    fireEvent.change(screen.getByLabelText('Тип подключения'), { target: { value: 'telegram' } })
    fireEvent.change(screen.getByLabelText('URL проверки состояния'), { target: { value: 'https://gateway.example/health' } })
    fireEvent.change(screen.getByLabelText('Секретный токен'), { target: { value: 'private-test-token' } })
    selectTab('Создать')

    expect(await screen.findByText('Office gateway')).toBeInTheDocument()
    expect(screen.getByText('Токен защищен')).toBeInTheDocument()
    expect(screen.queryByDisplayValue('private-test-token')).not.toBeInTheDocument()
  })
})
