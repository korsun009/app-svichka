import type { BackendCommand } from './contracts'

export function backendCommandTimeout(command: BackendCommand): number {
  // Switching can capture chats, retry activation and relaunch the previous
  // profile after rollback. Keep the bridge alive through that recovery.
  if (command === 'switchProfile') return 330_000
  if (command === 'manageIntegration') return 150_000
  if (command === 'runStudio') return 255_000
  if (command === 'openCodex') return 120_000
  if (command === 'restoreBackup' || command === 'prepareLogin' || command === 'captureProfile' ||
      command === 'beginProfileLogin' || command === 'finishProfileLogin' || command === 'cancelProfileLogin') return 240_000
  if (command === 'getLimits' || command === 'refreshLimits') return 180_000
  return 30_000
}
