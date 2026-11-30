import { win32 } from 'node:path'
import { existsSync } from 'node:fs'
import type { App, LaunchItems, LoginItemSettings } from 'electron'

export const autostartName = 'CodexAccountSwitcher'
export const autostartArgument = '--switcher-autostart'
export const clearAutostartArgument = '--switcher-clear-autostart'

type LoginSettings = {
  getLoginItemSettings: (options?: Parameters<App['getLoginItemSettings']>[0]) => Pick<LoginItemSettings, 'launchItems'>
  setLoginItemSettings: (options: Parameters<App['setLoginItemSettings']>[0]) => void
}

function samePath(left: string, right: string): boolean {
  return win32.normalize(left).toLowerCase() === win32.normalize(right).toLowerCase()
}

function findEntry(settings: LoginSettings): LaunchItems | undefined {
  return settings.getLoginItemSettings().launchItems.find(item => item.scope === 'user' &&
    item.name.toLowerCase() === autostartName.toLowerCase())
}

function ownsEntry(item: LaunchItems | undefined): item is LaunchItems {
  return item?.args.length === 1 && item.args[0] === autostartArgument
}

export function syncAutostart(settings: LoginSettings, executable: string, openAtLogin: boolean, requested = false): void {
  const entry = findEntry(settings)
  if (entry && !ownsEntry(entry)) return
  if (!requested && entry && !samePath(entry.path, executable) && existsSync(entry.path)) return
  if (entry?.path && samePath(entry.path, executable) && openAtLogin && !requested) return
  if (!openAtLogin && !entry) return
  settings.setLoginItemSettings({
    name: autostartName,
    path: executable,
    args: [autostartArgument],
    openAtLogin,
    enabled: requested || (entry?.enabled ?? true)
  })
}

export function clearAutostart(settings: LoginSettings, executable: string): void {
  const entry = findEntry(settings)
  if (ownsEntry(entry) && samePath(entry.path, executable)) syncAutostart(settings, executable, false)
}

export function autostartMatches(settings: LoginSettings, executable: string, enabled: boolean): boolean {
  const entry = findEntry(settings)
  return enabled ? ownsEntry(entry) && entry.enabled && samePath(entry.path, executable) : !ownsEntry(entry)
}