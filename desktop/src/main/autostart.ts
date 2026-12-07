import { win32 } from 'node:path'
import { existsSync } from 'node:fs'
import type { App, LaunchItems } from 'electron'
import { invokeWindows, psQuote } from './windows-installation'

export const autostartName = 'Svichka'
const legacyAutostartName = 'CodexAccountSwitcher'
const legacyExecutableName = 'codex account switcher.exe'
export const autostartArgument = '--switcher-autostart'
export const clearAutostartArgument = '--switcher-clear-autostart'

type LoginSettings = {
  readEntries: () => Promise<LaunchItems[]>
  setLoginItemSettings: (options: Parameters<App['setLoginItemSettings']>[0]) => void | Promise<void>
}

export async function readAutostartEntries(names: readonly string[] = [autostartName, legacyAutostartName]): Promise<LaunchItems[]> {
  // Electron 43 drops switches from launchItems.args and filters entries by executable path.
  // Read only our named user entries, including the previous executable after a move or rename.
  const { stdout } = await invokeWindows(String.raw`
    $run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run')
    $approved = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run')
    try {
      $rows = foreach ($name in @(${names.map(psQuote).join(',')})) {
        if ($null -eq $run) { continue }
        $command = $run.GetValue($name, $null, 'DoNotExpandEnvironmentNames')
        if ($null -eq $command) { continue }
        $approval = if ($approved) { $approved.GetValue($name) }
        [pscustomobject]@{
          name = $name
          command = if ($run.GetValueKind($name) -eq 'String') { [string]$command } else { '' }
          enabled = ($null -eq $approval -or $approval[0] -in 0, 2, 6)
        }
      }
      ConvertTo-Json -InputObject @($rows) -Compress
    } finally {
      if ($run) { $run.Dispose() }
      if ($approved) { $approved.Dispose() }
    }
  `)
  const rows: { name: string; command: string; enabled: boolean }[] = JSON.parse(stdout)
  return rows.map(({ name, command, enabled }) => {
    const owned = /^(?:"([^"]+)"|([^\s"]+))[ \t]+--switcher-autostart$/.exec(command)
    return { name, scope: 'user', path: owned?.[1] ?? owned?.[2] ?? '', args: owned ? [autostartArgument] : [], enabled }
  })
}

function samePath(left: string, right: string): boolean {
  return win32.normalize(left).toLowerCase() === win32.normalize(right).toLowerCase()
}

function findEntry(entries: LaunchItems[], name = autostartName): LaunchItems | undefined {
  return entries.find(item => item.scope === 'user' && item.name.toLowerCase() === name.toLowerCase())
}

function ownsEntry(item: LaunchItems | undefined): item is LaunchItems {
  return item?.args.length === 1 && item.args[0] === autostartArgument
}

function findOwnedLegacy(entries: LaunchItems[]): LaunchItems | undefined {
  const legacy = findEntry(entries, legacyAutostartName)
  return ownsEntry(legacy) && win32.basename(legacy.path).toLowerCase() === legacyExecutableName ? legacy : undefined
}

export async function syncAutostart(settings: LoginSettings, executable: string, openAtLogin: boolean, requested = false): Promise<void> {
  await applyAutostart(settings, await settings.readEntries(), executable, openAtLogin, requested)
}

async function applyAutostart(settings: LoginSettings, entries: LaunchItems[], executable: string, openAtLogin: boolean, requested: boolean): Promise<void> {
  const current = findEntry(entries)
  const entry = ownsEntry(current) ? current : undefined
  if (current && !entry && (!requested || openAtLogin)) return
  if (!requested && entry && !samePath(entry.path, executable) && existsSync(entry.path)) return
  const ownedLegacy = findOwnedLegacy(entries)
  const migrate = ownedLegacy && (requested || samePath(win32.dirname(ownedLegacy.path), win32.dirname(executable)) ||
    !existsSync(ownedLegacy.path)) ? ownedLegacy : undefined
  if (!entry && ownedLegacy && !migrate) return

  if ((openAtLogin || entry) && !(entry?.path && samePath(entry.path, executable) && openAtLogin && !requested)) {
    await settings.setLoginItemSettings({
      name: autostartName,
      path: executable,
      args: [autostartArgument],
      openAtLogin,
      enabled: requested || (entry?.enabled ?? migrate?.enabled ?? true)
    })
  }
  if (migrate) {
    await settings.setLoginItemSettings({
      name: legacyAutostartName,
      path: migrate.path,
      args: [autostartArgument],
      openAtLogin: false,
      enabled: false
    })
  }
}

export async function clearAutostart(settings: LoginSettings, executable: string): Promise<void> {
  const entries = await settings.readEntries()
  const entry = findEntry(entries)
  if (ownsEntry(entry) && samePath(entry.path, executable)) await applyAutostart(settings, entries, executable, false, false)
}

export async function autostartMatches(settings: LoginSettings, executable: string, enabled: boolean): Promise<boolean> {
  const entries = await settings.readEntries()
  const entry = findEntry(entries)
  if (enabled) return ownsEntry(entry) && entry.enabled && samePath(entry.path, executable)
  return !ownsEntry(entry) && !findOwnedLegacy(entries)
}
