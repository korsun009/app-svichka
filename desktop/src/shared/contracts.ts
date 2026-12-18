export const backendCommands = [
  'manageIntegration', 'getAutomation', 'setAutomation', 'getStudio', 'configureStudio', 'runStudio',
  'listPeers', 'createPeer', 'deletePeer', 'testPeer', 'getPeerSwitchStatus', 'getPeerListener', 'configurePeerListener',
  'bootstrap',
  'listProfiles',
  'addProfile',
  'updateProfile',
  'deleteProfile',
  'captureProfile',
  'createProfileFromCurrentLogin',
  'prepareLogin',
  'beginProfileLogin',
  'finishProfileLogin',
  'cancelProfileLogin',
  'switchProfile',
  'startProfileSwitch',
  'getSwitchStatus',
  'getRuntime',
  'getLimits',
  'refreshLimits',
  'getResetAnnouncements',
  'archiveResetAnnouncement',
  'openResetSource',
  'setTimeZone',
  'setNotificationSeconds',
  'createBackup',
  'getBackups',
  'restoreBackup',
  'deleteBackup',
  'listLogs',
  'writeInventory',
  'ensureFileAuth',
  'getDiagnostics',
  'getSettings',
  'setCodexHome',
  'setLanguage',
  'setTheme',
  'setWindowBehavior',
  'setContinueActiveChats',
  'setRealtimeChats',
  'setRetention',
  'openCodex',
  'openConfig',
  'listRemoteConnections',
  'createRemoteConnection',
  'testRemoteConnection',
  'deleteRemoteConnection',
  'getApiStatus',
  'getApiCatalog',
  'configureApi',
  'listApiKeys',
  'createApiKey',
  'deleteApiKey'
] as const

export type BackendCommand = (typeof backendCommands)[number]

export interface ProfileSummary {
  name: string
  displayName: string
  active: boolean
  hasCredentials: boolean
  credentialStatus: 'ready' | 'missing' | 'invalid' | 'expired' | 'unknown'
  icon?: string | null
}

export interface LimitWindow {
  percentLeft: number | null
  resetAt: string | null
}

export interface ProfileLimits {
  active?: boolean
  loginRequired?: boolean
  greetingStatus?: 'checking'|'confirmed'|'unconfirmed'|'failed'|null
  name: string
  displayName: string
  success: boolean
  planName?: string | null
  banked?: { availableCount: number; credits: { grantedAt: string | null; expiresAt: string | null }[] | null } | null
  fiveHour: LimitWindow | null
  monthly?: LimitWindow | null
  hasUnrecognizedWindows?: boolean
  weekly: LimitWindow | null
  fetchedAt: string | null
  error: string | null
}

export interface BackupSummary {
  id: string
  createdAt: string
  verified: boolean
  kind?: 'automatic' | 'manual' | 'other'
}

export interface RuntimeSummary {
  state: 'running' | 'updating' | 'closed'
  version: string | null
  verified: boolean
}

export interface SwitchProfileResult {
  success: boolean
  message: string
  warning?: 'captureUnavailable' | 'continuationIncomplete' | null
}

export interface SwitchChatDetail {
  id: string
  title: string
  state: 'sent' | 'alreadyStarted' | 'pending' | 'unavailable' | 'uncertain' | 'attempted' | 'interrupted' | 'skipped'
}

export interface SwitchStatus {
  chats?: SwitchChatDetail[] | null
  draftsUnverified?: boolean
  availableDrafts?: number
  restoredDrafts?: number
  phase: 'starting' | 'waiting' | 'checking' | 'rechecking' | 'observing' | 'sending' | 'complete' | 'incomplete' | 'replaced' | 'failed'
  deadline: number | null
  durationMs: number
  sent?: number | null
  resumed?: number | null
  unconfirmed?: number | null
  message: string | null
  warning: string | null
}

export interface ActivityLogEntry {
  at: string
  event: string
  result: string
}

export type ApiGroup = 'runtime' | 'profiles' | 'limits' | 'settings' | 'backups' | 'logs' | 'automation' | 'peers' | 'studio' | 'studioConfig' | 'pi'
export interface ApiAction { id: string; group: ApiGroup; command: string; route: string; write: boolean }

export interface LocalApiStatus {
  enabled: boolean
  port: number
  endpoint: string
  running: boolean
}

export type LocalApiAccess = 'read' | 'control'

export interface LocalApiKey {
  groups: ApiGroup[]
  id: string
  label: string
  createdAt: string
  access: LocalApiAccess
}

export interface NewLocalApiKey extends LocalApiKey {
  secret: string
}

export interface DiagnosticsSummary {
  backendVersion: string
  codexHome: string | null
  codexShells: number
  codexAppServers: number
  remoteApiConfigured: boolean
  warnings: string[]
}

export interface WindowBehavior {
  startAtLogin: boolean
  loginMode: 'window' | 'tray'
  closeAction: 'quit' | 'tray'
}

export const defaultWindowBehavior: Readonly<WindowBehavior> = {
  startAtLogin: false, loginMode: 'window', closeAction: 'quit'
}

export function isWindowBehavior(value: unknown): value is WindowBehavior {
  return value !== null && typeof value === 'object' &&
    'startAtLogin' in value && typeof value.startAtLogin === 'boolean' &&
    'loginMode' in value && (value.loginMode === 'window' || value.loginMode === 'tray') &&
    'closeAction' in value && (value.closeAction === 'quit' || value.closeAction === 'tray')
}

export interface BootstrapData {
  profiles: ProfileSummary[]
  limits: ProfileLimits[]
  diagnostics: DiagnosticsSummary
  runtime?: RuntimeSummary
  settings: {
    language: 'ru' | 'en' | 'zh'
    theme: 'system' | 'dark' | 'light'
    timeZone?: string
    notificationSeconds?: number
    windowBehavior?: WindowBehavior
    continueActiveChats?: boolean
    realtimeChats?: boolean
    pendingProfileLogin?: boolean
    backupDays?: number
    pruneManualBackups?: boolean
    logDays?: number
    chatSnapshot?: {
      capturedAt: string
      chats: { id: string; title: string; status: string; unread: boolean; activeFlags: string[]; turnStatus: string | null; error: string | null; continuation: string }[]
    } | null
  }
}

export interface BridgeRequest {
  id: string
  command: BackendCommand | TransferCommand
  payload?: unknown
}

export interface BridgeResponse<T = unknown> {
  id: string
  ok: boolean
  data: T | null
  error: string | null
}

export interface UpdateState {
  errorStage?: 'prepare' | 'permissions'
  githubUnavailable?: boolean
  notes?: string
  supported: boolean
  phase: 'disabled' | 'idle' | 'checking' | 'available' | 'handing-off' | 'up-to-date' | 'error'
  currentVersion: string
  availableVersion: string | null
  releaseDate: string | null
  downloadPercent: number | null
  announcement: string | null
}

export interface RemoteConnectionSummary {
  id: string
  displayName: string
  access: LocalApiAccess
  groups: ApiGroup[]
  endpoint: string
  createdUtc: string
}

export interface RemoteConnectionTestResult {
  success: boolean
  statusCode: number | null
  message: string
}

export interface UpdateApi {
  get(): Promise<UpdateState>
  check(): Promise<UpdateState>
  start(): Promise<UpdateState>
  dismiss(version: string): Promise<UpdateState>
}

export type TransferCommand = 'exportProfiles' | 'importProfiles'
export interface TransferResult { canceled: boolean; count?: number; error?: string }
export interface DesktopApi {
  welcomeEnabled?: boolean
  welcomeUpgrade?: boolean
  desktopNotices?: import('./desktop-notices').NoticeSettingsApi
  exportProfiles(names: string[], password: string): Promise<TransferResult>
  importProfiles(password: string): Promise<TransferResult>
  invoke<T>(command: BackendCommand, payload?: unknown): Promise<BridgeResponse<T>>
  selectCodexHome(title?: string): Promise<string | null>
  openCompatibilityIssues(): Promise<void>
  confirmStartup?(): Promise<void>
  saveLogs(): Promise<{ canceled: boolean; error?: string }>
  updates: UpdateApi
}

export function isBackendCommand(value: unknown): value is BackendCommand {
  return typeof value === 'string' && (backendCommands as readonly string[]).includes(value)
}
