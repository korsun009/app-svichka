export const IPC_SAVE_LOGS = 'switcher:save-logs'
export const IPC_OPEN_COMPATIBILITY = 'switcher:open-compatibility'
export const IPC_EXPORT_PROFILES = 'switcher:export-profiles'
export const IPC_IMPORT_PROFILES = 'switcher:import-profiles'
export const IPC_INVOKE = 'switcher:invoke'
export const IPC_SELECT_CODEX_HOME = 'switcher:select-codex-home'
export const IPC_UPDATE_GET = 'switcher:update:get'
export const IPC_UPDATE_CHECK = 'switcher:update:check'
export const IPC_UPDATE_DOWNLOAD = 'switcher:update:download'
export const IPC_UPDATE_INSTALL = 'switcher:update:install'
export const IPC_UPDATE_OPEN_RELEASE = 'switcher:update:open-release'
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
  IPC_UPDATE_DOWNLOAD,
  IPC_UPDATE_INSTALL,
  IPC_UPDATE_OPEN_RELEASE,
  IPC_RENDERER_READY,
] as const
