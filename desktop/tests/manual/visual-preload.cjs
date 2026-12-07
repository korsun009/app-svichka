const { contextBridge, ipcRenderer } = require('electron')

const at = '2026-11-29T12:00:00.000Z'
const reset = '2026-11-29T16:30:00.000Z'
const runtime = { state: 'running', version: '26.1127.5311.0', verified: false }
const welcome = process.env.SVICHKA_VISUAL_WELCOME
const profiles = welcome === 'first' ? [] : [
  { name: 'personal', displayName: 'Личный Codex', icon: 'emoji:🧑‍💻', credentialStatus: 'ready', hasCredentials: true, active: true },
  { name: 'work', displayName: 'Рабочий', icon: 'lucide:briefcase-business', credentialStatus: 'ready', hasCredentials: true, active: false },
  { name: 'lab', displayName: 'Эксперименты с длинным названием', icon: 'lucide:flask-conical', credentialStatus: 'expired', hasCredentials: true, active: false },
  { name: 'study', displayName: 'Учёба', icon: 'lucide:graduation-cap', credentialStatus: 'missing', hasCredentials: false, active: false }
]
const settings = {
  language: 'ru',
  theme: process.env.SVICHKA_VISUAL_THEME === 'light' ? 'light' : 'dark',
  windowBehavior: { startAtLogin: false, loginMode: 'window', closeAction: 'quit' },
  realtimeChats: true,
  continueActiveChats: false,
  backupDays: 30,
  logDays: 7,
  pruneManualBackups: false,
  pendingProfileLogin: false,
  chatSnapshot: {
    capturedAt: at,
    chats: [
      { id: 'fixture-1', title: 'Рефакторинг списка задач', status: 'active', unread: true, activeFlags: [], turnStatus: 'inProgress', error: null, continuation: 'sent' },
      { id: 'fixture-2', title: 'Проверка совместимости', status: 'idle', unread: false, activeFlags: [], turnStatus: 'failed', error: 'Synthetic failure', continuation: 'skipped' }
    ]
  }
}
const limits = [
  { name: 'personal', displayName: 'Личный Codex', success: true, planName: 'Pro 100', banked: { availableCount: 1, credits: [{ grantedAt: at, expiresAt: reset }] }, fiveHour: { percentLeft: 78, resetAt: reset }, weekly: { percentLeft: 42, resetAt: '2026-12-05T13:00:00Z' }, fetchedAt: at, error: null },
  { name: 'work', displayName: 'Рабочий', success: true, planName: 'Plus', fiveHour: { percentLeft: 12, resetAt: reset }, weekly: { percentLeft: 60, resetAt: '2026-12-02T10:30:00Z' }, fetchedAt: at, error: null },
  { name: 'lab', displayName: 'Эксперименты с длинным названием', success: false, fiveHour: null, weekly: { percentLeft: 0, resetAt: null }, fetchedAt: at, error: null }
]
const resetExample = {
  id: 'preview', scheduledUtc: new Date(Date.now() + 5600000).toISOString(),
  kind: 'banked', probability: 'high', execution: 'pending', placement: 'current',
  messages: {
    ru: [{ text: 'Ожидается выдача дополнительного сброса. ' }, { text: 'Источник', href: 'https://example.com/announcement' }],
    en: [{ text: 'An additional reset is expected.' }], zh: [{ text: '预计将发放一次额外重置。' }]
  }
}
const resetBoard = {
  current: [{ announcement: resetExample, accounts: [{ name: 'work', displayName: 'Рабочий', state: 'waiting', observedAt: null }], archivedAt: null, forced: false }],
  history: [{ announcement: { ...resetExample, id: 'preview-archived', execution: 'reported', placement: 'history', scheduledUtc: at },
    accounts: [{ name: 'work', displayName: 'Рабочий', state: 'received', observedAt: at }], archivedAt: at, forced: false }]
}
const diagnostics = { backendVersion: '3.2.0', codexHome: 'C:\\Users\\fixture\\.codex', codexShells: 1, codexAppServers: 1, remoteApiConfigured: true, warnings: [] }
const backups = [
  { id: 'manual-20261129-121400-421', createdAt: at, verified: true, kind: 'manual' },
  { id: 'pre-switch-20261129-120000-000', createdAt: at, verified: true, kind: 'automatic' },
  { id: 'pre-switch-20261128-090000-000', createdAt: '2026-11-28T09:00:00.000Z', verified: false, kind: 'automatic' }
]
const logs = [
  { at, event: 'profile.switch', result: 'success' },
  { at, event: 'limits.refresh', result: 'partial' },
  { at, event: 'backup.create', result: 'failed' }
]
const keys = [
  { id: 'first', label: 'Статус в домашней панели', access: 'read', groups: ['runtime','limits'], createdAt: at },
  { id: 'second', label: 'Локальная автоматизация', access: 'control', groups: ['settings'], createdAt: at }
]
let apiConfig = { enabled: true, port: 8766 }
const connections = [{ id: 'integration', displayName: 'Внутренний шлюз', endpoint: 'https://gateway.example/health', access: 'read', groups: ['limits','profiles'], createdUtc: at }]
const update = { supported: true, phase: 'available', currentVersion: '4.0.0', availableVersion: '4.0.1', notes: 'Исправлено отображение времени сброса.\nДобавлены переводы сообщества.', releaseDate: null, downloadPercent: null, announcement: null }

let pending
const switchTickets = new Map()
const countdownMs = 30_000
let switchPhase = process.env.CODEX_SWITCHER_VISUAL_STACK === '1' ? 'waiting' : 'incomplete'
ipcRenderer.on('visual:switch-phase', (_event, phase) => { switchPhase = phase })
let keySequence = 0
const commands = {
  bootstrap: () => ({ profiles, limits: [], runtime, diagnostics, settings }),
  listProfiles: () => profiles,
  getRuntime: () => runtime,
  getSettings: () => settings,
  getBackups: () => backups,
  listLogs: () => logs,
  getLimits: () => limits,
  getResetAnnouncements: () => resetBoard,
  setTimeZone: ({ timeZone }) => { settings.timeZone = timeZone; return { timeZone } },
  refreshLimits: () => limits,
  startProfileSwitch: () => {
    for (const ticket of switchTickets.values()) ticket.replaced = true
    const operationId = String(switchTickets.size + 1)
    switchTickets.set(operationId, { deadline: Date.now() + countdownMs, replaced: false })
    return { operationId }
  },
  getSwitchStatus: ({ operationId }) => {
    const ticket = switchTickets.get(operationId)
    const phase = ticket.replaced ? 'replaced' : switchPhase
    return { phase, deadline: ticket.deadline, durationMs: countdownMs, message: null, warning: phase === 'incomplete' ? 'continuationIncomplete' : null }
  },
  getApiCatalog: () => ['runtime','profiles','limits','settings','backups','logs'].map(group => ({group})),
  configureApi: payload => (apiConfig = payload),
  getApiStatus: () => ({ ...apiConfig, endpoint: `http://127.0.0.1:${apiConfig.port}/v1`, running: apiConfig.enabled }),
  listApiKeys: () => keys,
  listRemoteConnections: () => connections,
  beginProfileLogin: payload => { pending = payload; settings.pendingProfileLogin = true; return { success: true } },
  finishProfileLogin: () => {
    if (pending?.displayName) profiles.push({ ...pending, name: 'fixture-created', credentialStatus: 'ready', hasCredentials: true, active: false })
    pending = null
    settings.pendingProfileLogin = false
    return { success: true }
  },
  cancelProfileLogin: () => { pending = null; settings.pendingProfileLogin = false; return { success: true } },
  setTheme: ({ theme }) => { settings.theme = theme; return { theme } },
  setWindowBehavior: behavior => { settings.windowBehavior = behavior; return behavior },
  setContinueActiveChats: ({ enabled }) => { settings.continueActiveChats = enabled; return { enabled } },
  setLanguage: ({ language }) => { settings.language = language; return { language } },
  createApiKey: ({ label, access, groups }) => {
    const key = { id: 'fixture-' + ++keySequence, label, access, groups, createdAt: at }
    keys.push(key)
    return { ...key, secret: 'fixture-only-key' }
  },
  deleteApiKey: ({ id }) => { keys.splice(keys.findIndex(key => key.id === id), 1); return { deleted: true } }
}

const noticePrefs = {updates: true, switches: true, resets: true}
contextBridge.exposeInMainWorld('codexSwitcher', {
  welcomeEnabled: welcome === 'first' || welcome === 'upgrade',
  desktopNotices: {
    get: async () => ({ ...noticePrefs }),
    set: async (key, value) => ({ ...Object.assign(noticePrefs, { [key]: value }) }),
    transition: async () => {},
    onOpenReset: () => () => {}
  },
  invoke: async (command, payload) => {
    if (!Object.hasOwn(commands, command)) throw new Error('Unexpected fixture command: ' + command)
    return { id: 'visual-fixture', ok: true, data: commands[command](payload), error: null }
  },
  openCompatibilityIssues: async () => {},
  saveLogs: async () => ({ canceled: false }),
  selectCodexHome: async () => null,
  exportProfiles: async () => ({ canceled: true }),
  importProfiles: async () => ({ canceled: true }),
  updates: {
    get: async () => update,
    check: async () => update,
    start: async () => update,
    dismiss: async () => update
  }
})
