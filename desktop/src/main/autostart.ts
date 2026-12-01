import { win32 } from 'node:path'
import { existsSync } from 'node:fs'
import type { App, LaunchItems, LoginItemSettings } from 'electron'

export const autostartName = 'Svichka'
const legacyAutostartName = 'CodexAccountSwitcher'
const legacyExecutableName = 'codex account switcher.exe'
export const autostartArgument = '--switcher-autostart'
export const clearAutostartArgument = '--switcher-clear-autostart'

type LoginSettings = {
  getLoginItemSettings: (options?: Parameters<App['getLoginItemSettings']>[0]) => Pick<LoginItemSettings, 'launchItems'>
  setLoginItemSettings: (options: Parameters<App['setLoginItemSettings']>[0]) => void
}

function samePath(left: string, right: string): boolean {
  return win32.normalize(left).toLowerCase() === win32.normalize(right).toLowerCase()
}

function findEntry(settings: LoginSettings, name = autostartName): LaunchItems | undefined {
  return settings.getLoginItemSettings().launchItems.find(item => item.scope === 'user' &&
    item.name.toLowerCase() === name.toLowerCase())
}

function ownsEntry(item: LaunchItems | undefined): item is LaunchItems {
  return item?.args.length === 1 && item.args[0] === autostartArgument
}

export function syncAutostart(settings: LoginSettings, executable: string, openAtLogin: boolean, requested = false): void {
  const entry = findEntry(settings)
  if (entry && !ownsEntry(entry)) return
  if (!requested && entry && !samePath(entry.path, executable) && existsSync(entry.path)) return
  const legacy = findEntry(settings, legacyAutostartName)
  const ownedLegacy = ownsEntry(legacy) && win32.basename(legacy.path).toLowerCase() === legacyExecutableName ? legacy : undefined
  const migrate = ownedLegacy && (requested || samePath(win32.dirname(ownedLegacy.path), win32.dirname(executable)) ||
    !existsSync(ownedLegacy.path)) ? ownedLegacy : undefined
  if (!entry && ownedLegacy && !migrate) return

  if ((openAtLogin || entry) && !(entry?.path && samePath(entry.path, executable) && openAtLogin && !requested)) {
    settings.setLoginItemSettings({
      name: autostartName,
      path: executable,
      args: [autostartArgument],
      openAtLogin,
      enabled: requested || (entry?.enabled ?? migrate?.enabled ?? true)
    })
  }
  if (migrate) {
    settings.setLoginItemSettings({
      name: legacyAutostartName,
      path: migrate.path,
      args: [autostartArgument],
      openAtLogin: false,
      enabled: false
    })
  }
}

export function clearAutostart(settings: LoginSettings, executable: string): void {
  const entry = findEntry(settings)
  if (ownsEntry(entry) && samePath(entry.path, executable)) syncAutostart(settings, executable, false)
}

export function autostartMatches(settings: LoginSettings, executable: string, enabled: boolean): boolean {
  const entry = findEntry(settings)
  return enabled ? ownsEntry(entry) && entry.enabled && samePath(entry.path, executable) : !ownsEntry(entry)
}
