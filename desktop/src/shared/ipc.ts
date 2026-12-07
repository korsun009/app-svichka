import { windowControlChannel } from './window-controls'

export const IPC_SAVE_LOGS = 'switcher:save-logs'
export const IPC_OPEN_COMPATIBILITY = 'switcher:open-compatibility'
export const IPC_EXPORT_PROFILES = 'switcher:export-profiles'
export const IPC_IMPORT_PROFILES = 'switcher:import-profiles'
export const IPC_INVOKE = 'switcher:invoke'
export const IPC_SELECT_CODEX_HOME = 'switcher:select-codex-home'
export const IPC_UPDATE_GET = 'switcher:update:get'
export const IPC_UPDATE_CHECK = 'switcher:update:check'
export const IPC_UPDATE_START = 'switcher:update:start'
export const IPC_UPDATE_DISMISS = 'switcher:update:dismiss'
export const IPC_RENDERER_READY = 'switcher:renderer-ready'
export const rendererReadinessArgument = '--switcher-confirm-startup'
export const allowedIpcChannels = [
  IPC_SAVE_LOGS,
  IPC_OPEN_COMPATIBILITY,
  IPC_EXPORT_PROFILES,
  IPC_IMPORT_PROFILES,
  IPC_INVOKE,
  IPC_SELECT_CODEX_HOME,
  IPC_UPDATE_GET,
  IPC_UPDATE_CHECK,
  IPC_UPDATE_START,
  IPC_UPDATE_DISMISS,
  IPC_RENDERER_READY,
  windowControlChannel,
] as const
