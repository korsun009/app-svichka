import { app, BrowserWindow, dialog } from 'electron'
import applicationIcon from '../../build/icon.ico?asset'
import { spawn } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { lstat, mkdir, readFile, readdir, rename, unlink, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { createInterface } from 'node:readline'
import { setTimeout as sleep } from 'node:timers/promises'
import { copyOwnedFiles, createOwnedUpdateDirectory, removeUpdateDirectory, replacePortableFiles, snapshotSwitcherDatabase } from './portable-update-files'
import { createUpdateRequest, downloadRelease, githubAsset, type Candidate } from './release-download'
import { readBounded, verifyFile, type Baseline, type TransferProgress } from './update-differential'
import { compareVersions, MANIFEST_NAME, validVersion, verifyUpdateManifest, type SignedManifest } from './update-manifest'
import {
  assertMachineNsisTarget, assertPlainWindowsPath, assertWindowsSignature, encodedScript, executableName, getInstallation, getRegistrations,
  installerArguments, invokeWindows, machineNsisTargetProbe, msiRemovalArguments, plainWindowsPathCommand,
  plainWindowsPathProbe, psQuote, runWindowsScript,
  verifyInstalledRegistration, verifyMsiIdentity, verifyWindowsExecutable,
  versionFromRegistration, type Installation
} from './windows-installation'
import { UpdateManager } from './update-manager'
import { ReleaseNetworkWorker } from './release-network'
import { createReleaseDiscoveryCache } from './release-discovery-cache'
import type { BackendClient } from './backend-client'
import { createFixtureReleaseManager } from './update-test-fixture'
import { WORKER_EXECUTABLE } from '../shared/branding'

const validToken = (token: string | undefined): token is string => Boolean(token && /^[a-f0-9]{32}$/.test(token))
const token = () => randomUUID().replaceAll('-', '')
const statusTimeout = 45_000
const dataRoot = () => process.env.CODEX_SWITCHER_DATA_DIR || join(app.getPath('appData'), 'CodexAccountSwitcher')
const root = () => {
  if (!process.env.LOCALAPPDATA) throw new Error('No local update storage')
  return join(process.env.LOCALAPPDATA, 'CodexAccountSwitcher', 'updates')
}
const session = (id: string) => join(root(), 'session-' + id)
const marker = (folder: string, name: string) => writeFile(join(folder, name), '', { flag: 'wx' })
const present = async (path: string) => {
  const stat = await lstat(path).catch(reason => { if (reason.code === 'ENOENT') return null; throw reason })
  if (stat?.isSymbolicLink()) throw new Error('Linked update data')
  return stat
}
const marked = async (folder: string, name: string) => Boolean(await present(join(folder, name)))
const getArg = (name: string) => process.argv.find(arg => arg.startsWith(name + '='))?.slice(name.length + 1)
const reservationPath = () => join(root(), 'active-update.json')

interface Request {
  id: string
  originalPid: number
  executable: string
  currentVersion: string
  candidate: Candidate
}

async function waitFor(condition: () => boolean | Promise<boolean>, timeout: number, error: string) {
  const deadline = Date.now() + timeout
  do {
    if (await condition()) return
    await sleep(200)
  } while (Date.now() < deadline)
  throw new Error(error)
}

function running(pid: number) {
  if (!Number.isSafeInteger(pid) || pid < 1) throw new Error('Invalid Switcher process')
  try { process.kill(pid, 0); return true } catch (reason) {
    if ((reason as NodeJS.ErrnoException).code === 'ESRCH') return false
    throw reason
  }
}

async function readRequest(id: string): Promise<Request> {
  const folder = session(id)
  const folderInfo = await present(folder)
  const document = await present(join(folder, 'request.json'))
  if (!folderInfo?.isDirectory() || !document?.isFile() || document.size > 100_000) throw new Error('Invalid update request')
  const request = JSON.parse(await readFile(join(folder, 'request.json'), 'utf8')) as Request
  if (request.id !== id || !validVersion(request.currentVersion) || !validVersion(request.candidate?.version) ||
    compareVersions(request.candidate.version, request.currentVersion) <= 0 ||
    typeof request.executable !== 'string' || !Number.isSafeInteger(request.originalPid) || request.originalPid < 1) throw new Error('Invalid Switcher update session')
  const manifest = verifyUpdateManifest(request.candidate.envelope, request.candidate.version)
  const artifact = manifest.artifacts.find(item => item.name === request.candidate.asset.name)
  if (!artifact) throw new Error('Invalid Switcher update artifact')
  request.candidate.asset = artifact
  return request
}


interface Reservation { id: string; helper: number }

async function readReservation(): Promise<Reservation | null> {
  const path = reservationPath()
  const info = await present(path)
  if (!info?.isFile() || info.size < 1 || info.size > 512) return null
  const document = JSON.parse(await readFile(path, 'utf8'))
  if (!document || !validToken(document.id) || !Number.isSafeInteger(document.helper) || document.helper < 1) return null
  return document
}

async function clearReservation(id: string) {
  if ((await readReservation())?.id === id) await unlink(reservationPath())
}

export const isUpdatedTrialLaunch = () => validToken(getArg('--switcher-update-result'))

async function helperIsLive(active: Reservation) {
  if (!running(active.helper)) return false
  const expected = join(session(active.id), 'helper', executableName)
  const { stdout } = await invokeWindows([
    "$row = Get-CimInstance Win32_Process -Filter 'ProcessId=" + active.helper + "'",
    "if ($row.ExecutablePath -ieq " + psQuote(expected) + ' -and $row.CommandLine -like ' +
      psQuote('*--switcher-update-helper=' + active.id + '*') + ") { [Console]::WriteLine('running') }"
  ].join('\n'), 15_000)
  return stdout.trim() === 'running'
}

export async function canStartDesktopDuringUpdate(): Promise<boolean> {
  if (!app.isPackaged || process.platform !== 'win32') return true
  const active = await readReservation()
  if (!active) return true
  const id = getArg('--switcher-update-result')
  if (active.id === id && validToken(id)) {
    const request = await readRequest(id)
    return await marked(session(id), 'trial-ready') &&
      process.execPath.toLowerCase() === request.executable.toLowerCase() &&
      app.getVersion() === request.candidate.version && process.arch === request.candidate.asset.arch
  }
  if (await helperIsLive(active)) return false
  // A terminated coordinator can still have an in-flight native installer.
  if (await marked(session(active.id), 'installation-started') && !await marked(session(active.id), 'cleanup')) return false
  await clearReservation(active.id)
  return true
}


function detachedChild(executable: string, args: string[], cwd?: string): Promise<ReturnType<typeof spawn>> {
  return new Promise((resolve, reject) => {
    const child = spawn(executable, args, { detached: true, stdio: 'ignore', cwd })
    child.once('error', reject)
    child.once('spawn', () => { child.unref(); resolve(child) })
  })
}

const detached = async (path: string, args: string[], cwd?: string) => (await detachedChild(path, args, cwd)).pid!
const hasExited = (child: ReturnType<typeof spawn>) => child.exitCode !== null || child.signalCode !== null

async function handoff(candidate: Candidate, installation: Installation, drain: () => Promise<boolean>): Promise<boolean> {
  await mkdir(root(), { recursive: true })
  if (!(await present(root()))?.isDirectory()) throw new Error('Invalid update storage')
  const id = token()
  const folder = session(id)
  await createOwnedUpdateDirectory(folder)
  let helperStarted = false
  let drained = false
  try {
    await copyOwnedFiles(installation.directory, join(folder, 'helper'))
    const request: Request = { id, candidate, executable: installation.executable, originalPid: process.pid, currentVersion: app.getVersion() }
    await writeFile(join(folder, 'request.json'), JSON.stringify(request), { flag: 'wx' })
    const helper = await detached(join(folder, 'helper', executableName), ['--switcher-update-helper=' + id], folder)
    helperStarted = true
    await writeFile(reservationPath(), JSON.stringify({ id, helper }), { flag: 'wx' })
    await waitFor(async () => {
      if (!running(helper)) throw new Error('Update helper exited')
      return marked(folder, 'ready')
    }, statusTimeout, 'Update helper did not become ready')
    if (!await drain()) {
      await marker(folder, 'cancel')
      return false
    }
    drained = true
    try { await marker(folder, 'install-authorized') }
    finally { app.quit() }
    return true
  } catch (error) {
    if (helperStarted && !drained) await marker(folder, 'cancel').catch(() => undefined)
    if (!helperStarted) await removeUpdateDirectory(root(), folder).catch(() => undefined)
    throw error
  }
}

export function createReleaseManager({ bridge, stopForUpdate }: { bridge: BackendClient; stopForUpdate: () => Promise<boolean> }): UpdateManager {
  if (!app.isPackaged && process.env.CODEX_SWITCHER_E2E === '1' && process.env.CODEX_SWITCHER_E2E_UPDATE_URL) return createFixtureReleaseManager(bridge)
  const network = new ReleaseNetworkWorker()
  let catalogTag: string | undefined
  let installation: Installation | undefined
  const currentVersion = app.getVersion()
  return new UpdateManager({
    currentVersion,
    ...createReleaseDiscoveryCache(bridge, () => getInstallation(), currentVersion),
    supported: app.isPackaged && process.platform === 'win32',
    discover: async () => { installation = await getInstallation(); return network.discover(installation, currentVersion) },
    handoff: candidate => handoff(candidate, installation!, stopForUpdate),
    refreshCatalog: async () => {
      const next = await network.readCatalog(catalogTag)
      if (!next) return
      if (!(await bridge.invoke('importCodexCompatibility', { catalog: next.catalog })).ok) throw new Error('Invalid compatibility catalog')
      catalogTag = next.etag
    },
    stopNetwork: () => network.stop(),
    loadDismissal: async () => {
      const response = await bridge.invoke<string>('getDismissedRelease')
      return response.ok ? response.data : null
    },
    saveDismissal: async version => {
      if (!(await bridge.invoke('dismissRelease', { version })).ok) throw new Error('Cannot save update dismissal')
    }
  })
}


interface RetainedPackage { candidate: Candidate; path: string; map: string | null }

async function readBaseline(installation: Installation, current: string): Promise<RetainedPackage | null> {
  try {
    const info = await present(join(root(), 'baseline.json'))
    if (!info?.isFile() || info.size > 100_000) return null
    const pointer = JSON.parse(await readFile(join(root(), 'baseline.json'), 'utf8'))
    if (!validToken(pointer.id) || pointer.version !== current) return null
    const directory = join(root(), 'base-' + pointer.id)
    if (!(await present(directory))?.isDirectory()) return null
    const manifest = verifyUpdateManifest(pointer.manifest, current)
    const asset = manifest.artifacts.find(item => item.kind === installation.kind && item.arch === installation.arch)
    if (!asset) return null
    const path = join(directory, asset.name)
    if (!(await present(path))?.isFile()) return null
    const map = asset.blockMap ? join(directory, asset.blockMap.name) : null
    return { path, map, candidate: { version: current, date: null, asset, envelope: pointer.manifest } }
  } catch { return null }
}

async function recoveryCandidate(request: Request, installation: Installation): Promise<Candidate> {
  const response = await createUpdateRequest()(githubAsset(request.currentVersion, MANIFEST_NAME))
  if (response.status !== 200) {
    await response.body?.cancel().catch(() => undefined)
    throw new Error('No trusted installer is available to restore the existing Switcher')
  }
  const envelope = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(await readBounded(response, 96 * 1024))) as SignedManifest
  const manifest = verifyUpdateManifest(envelope, request.currentVersion)
  const asset = manifest.artifacts.find(item => item.kind === installation.kind && item.arch === installation.arch)
  if (!asset) throw new Error('No matching installer is available to restore the existing Switcher')
  return { version: request.currentVersion, asset, envelope, date: null }
}

async function maintainBaselineCache(currentVersion: string) {
  const retained = JSON.parse(await readFile(join(root(), 'baseline.json'), 'utf8'))
  if (!validToken(retained.id)) throw new Error('Invalid base pointer')
  verifyUpdateManifest(retained.manifest, retained.version)
  const keep = retained.version === currentVersion ? 'base-' + retained.id : null
  for (const entry of await readdir(root())) {
    if (entry !== keep && /^base-[a-f0-9]{32}$/.test(entry)) {
      await removeUpdateDirectory(root(), join(root(), entry)).catch(() => undefined)
    }
  }
}

async function rememberBaseline(request: Request, download: Awaited<ReturnType<typeof downloadRelease>>) {
  const destination = join(root(), 'base-' + request.id)
  await createOwnedUpdateDirectory(destination)
  try {
    await rename(download.destination, join(destination, request.candidate.asset.name))
    if (download.map && request.candidate.asset.blockMap) {
      await rename(download.map, join(destination, request.candidate.asset.blockMap.name))
    }
    const tmp = join(session(request.id), 'baseline-pointer')
    await writeFile(tmp, JSON.stringify({ id: request.id, version: request.candidate.version, manifest: request.candidate.envelope }), { flag: 'wx' })
    await rename(tmp, join(root(), 'baseline.json'))
  } catch (error) {
    await removeUpdateDirectory(root(), destination).catch(() => undefined)
    throw error
  }
  await maintainBaselineCache(request.candidate.version)
}

const messages = {
  ru: { title: 'Обновление Svichka', preparing: 'Подготавливаем обновление…', downloading: 'Загружаем установщик', differential: 'Загружаем только изменения',
    installing: 'Устанавливаем обновление…', opening: 'Проверяем запуск новой версии…', uac: 'Windows не разрешила установить обновление. Повторить запрос?',
    retry: 'Повторить', cancel: 'Отмена', failed: 'Обновить Svichka не удалось.', recovered: 'Открываем прежнюю версию.' },
  en: { title: 'Svichka update', preparing: 'Preparing the update…', downloading: 'Downloading the full package', differential: 'Downloading changed blocks',
    installing: 'Installing the update…', opening: 'Checking that the new version opens…', uac: 'Windows did not approve installation. Ask again?',
    retry: 'Try again', cancel: 'Cancel', failed: 'Svichka could not update.', recovered: 'Reopening the previous version.' },
  zh: { title: 'Svichka 更新', preparing: '正在准备更新…', downloading: '正在下载完整安装包', differential: '仅下载更改的部分',
    installing: '正在安装更新…', opening: '正在检查新版本能否启动…', uac: 'Windows 未授权安装。是否重试？',
    retry: '重试', cancel: '取消', failed: 'Svichka 更新失败。', recovered: '正在打开原有版本。' }
}

async function updateWindow(version: string) {
  const locale = (app.getLocale() || 'en').slice(0, 2)
  const copy = messages[locale as keyof typeof messages] ?? messages.en
  const window = new BrowserWindow({ width: 420, height: 215, resizable: false, maximizable: false, minimizable: false, show: false,
    title: copy.title, icon: applicationIcon, backgroundColor: '#1c1d21', webPreferences: { contextIsolation: true, sandbox: true, nodeIntegration: false } })
  window.on('close', event => event.preventDefault())
  window.setMenuBarVisibility(false)
  window.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
  window.webContents.on('will-navigate', event => event.preventDefault())
  const svgFree = `<!doctype html><html><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
    <style>body{margin:24px;font:15px system-ui;color:#f2f1f1;background:#1c1d21}
    h1{font-size:23px;margin:0 0 13px}p{margin:12px 0;color:#c6c6cd}
    progress{width:100%;height:12px;accent-color:#ffa675}small{color:#c6c6cd}</style></head>
    <body><h1>${copy.title} ${version}</h1><p id="step">${copy.preparing}</p><progress max="100"></progress><p><small id="bytes"></small></p></body></html>`
  await window.loadURL('data:text/html;charset=utf-8,' + encodeURIComponent(svgFree))
  window.show()
  let last = 0
  function show(step: string, percent: number | null = null, stats = '') {
    if (!window.isDestroyed()) void window.webContents.executeJavaScript(`
      document.querySelector('#step').textContent = ${JSON.stringify(step)};
      document.querySelector('#bytes').textContent = ${JSON.stringify(stats)};
      const bar = document.querySelector('progress');
      ${percent === null ? "bar.removeAttribute('value')" : 'bar.value = ' + Math.max(0, Math.min(100, percent))}
    `).catch(() => undefined)
  }
  function report(progress: TransferProgress) {
    if (Date.now() - last < 150 && progress.written !== progress.total && progress.written !== 0) return
    last = Date.now()
    show(copy[progress.mode === 'full' ? 'downloading' : 'differential'], progress.written / progress.total * 100,
      new Intl.NumberFormat(locale, { style: 'unit', unit: 'megabyte', maximumFractionDigits: 1 }).format(progress.network / 1_000_000))
  }
  return { window, copy, show, report }
}

interface PackageFile { candidate: Candidate; path: string }
interface InstallerJob {
  install(): Promise<void>
  rollback(): Promise<void>
  finish(): Promise<void>
}

const packagePlaceholder = 'C:\\Switcher-Secure-Installer\\artifact.msi'
const adminTimeout = 50 * 60_000

function packageCommands(installation: Installation) {
  const msi = installation.kind === 'msi'
  const msiExecutable = "Join-Path ([Environment]::GetFolderPath('System')) 'msiexec.exe'"
  const command = (variable: string) => {
    const argumentsTemplate = installerArguments(installation, packagePlaceholder)
    return '$installerArgs = (' + psQuote(argumentsTemplate) + ').Replace(' + psQuote(packagePlaceholder) + ', ' + variable + ')\n' +
      'Invoke-Installer (' + (msi ? msiExecutable : variable) + ') $installerArgs'
  }
  const rollback = [
    msi ? [
      '$rollbackArgs = (' + psQuote(msiRemovalArguments(packagePlaceholder)) +
        ').Replace(' + psQuote(packagePlaceholder) + ', $newPackage)',
      'Invoke-Installer (' + msiExecutable + ') $rollbackArgs -Removing'
    ].join('\n') : '',
    command('$oldPackage')
  ].join('\n')
  return { install: command('$newPackage'), rollback }
}

function validatePackageScript(variable: string, file: PackageFile) {
  return [
    "if ((Get-FileHash -LiteralPath " + variable + " -Algorithm SHA256).Hash -ine '" + file.candidate.asset.sha256 +
      "') { throw 'Invalid update installer hash' }",
    assertWindowsSignature(variable)
  ].join('\n')
}

const invokeInstallerFunction = String.raw`
function Invoke-Installer([string]$exe, [string]$arguments, [switch]$Removing) {
  $working = [IO.Path]::GetDirectoryName($exe)
  [Console]::WriteLine('native-starting')
  $process = Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory $working -PassThru -Wait -WindowStyle Hidden
  [Console]::WriteLine('native-finished')
  if ($process.ExitCode -notin @(0,3010) -and (!$Removing -or $process.ExitCode -notin @(1605,1614))) {
    throw "Windows installer failed ($($process.ExitCode))"
  }
}
`

async function authorizeElevation(installation: Installation, next: PackageFile, previous: PackageFile, folder: string): Promise<InstallerJob | null> {
  const signalPrefix = 'Local\\CodexSwitcherUpdate-' + token() + '-'
  const statuses = ['installed', 'install-failed', 'restored', 'restore-failed']
  const { install, rollback } = packageCommands(installation)
  const privateName = 'Switcher-update-' + token()
  const flags = ['admin-install', 'admin-rollback', 'admin-commit', 'admin-cancel'] as const
  const flag = (name: typeof flags[number]) => psQuote(join(folder, name))
  const script = `
    $env:PSModulePath = Join-Path $PSHOME 'Modules'
    Set-Location -LiteralPath ([Environment]::GetFolderPath('System'))
    ${invokeInstallerFunction}
    ${plainWindowsPathProbe}
    ${machineNsisTargetProbe(installation)}
    function Send-Status([string]$status) {
      $evt = [Threading.EventWaitHandle]::OpenExisting((${psQuote(signalPrefix)} + $status))
      try { [void]$evt.Set() } finally { $evt.Dispose() }
    }
    function Wait-ForSignal([string[]]$paths) {
      $deadline = [DateTime]::UtcNow.AddMinutes(45)
      while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($item in $paths) {
          if (Test-Path -LiteralPath $item -PathType Leaf) { return [IO.Path]::GetFileName($item) }
        }
        Start-Sleep -Milliseconds 200
      }
      throw 'Update coordinator stopped responding'
    }
    if ((Wait-ForSignal @(${flag('admin-cancel')},${flag('admin-install')})) -ne 'admin-install') { exit 31 }
    $privateDirectory = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) ${psQuote(privateName)}
    if (Test-Path -LiteralPath $privateDirectory) { throw 'Update staging path already exists' }
    $secureAcl = [Security.AccessControl.DirectorySecurity]::new()
    $secureAcl.SetAccessRuleProtection($true, $false)
    $administrators = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $secureAcl.SetOwner($administrators)
    foreach ($sid in @($administrators, $system)) {
      $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
      $secureAcl.AddAccessRule($rule)
    }
    [void][IO.Directory]::CreateDirectory($privateDirectory, $secureAcl)
    $env:TEMP = $privateDirectory
    $env:TMP = $privateDirectory
    $newPackage = Join-Path $privateDirectory ${psQuote(next.candidate.asset.name)}
    $oldPackage = Join-Path $privateDirectory ${psQuote(previous.candidate.asset.name)}
    $attempted = $false
    try {
      try {
        ${plainWindowsPathCommand(installation.directory)}
        Assert-SwitcherNsisTarget
        ${plainWindowsPathCommand(next.path)}
        ${plainWindowsPathCommand(previous.path)}
        [IO.File]::Copy(${psQuote(next.path)}, $newPackage, $false)
        [IO.File]::Copy(${psQuote(previous.path)}, $oldPackage, $false)
        ${validatePackageScript('$newPackage', next)}
        ${validatePackageScript('$oldPackage', previous)}
        $attempted = $true
        ${install}
        Send-Status 'installed'
      } catch {
        Send-Status 'install-failed'
      }
      $decision = Wait-ForSignal @(${flag('admin-rollback')},${flag('admin-commit')},${flag('admin-cancel')})
      if ($decision -eq 'admin-rollback') {
        try {
          if ($attempted) {
            ${plainWindowsPathCommand(installation.directory, true)}
            Assert-SwitcherNsisTarget -Recovering
            ${rollback}
          }
          Send-Status 'restored'
        } catch { Send-Status 'restore-failed'; exit 32 }
      }
    } finally {
      [IO.File]::Delete($newPackage)
      [IO.File]::Delete($oldPackage)
      [IO.Directory]::Delete($privateDirectory)
    }
  `
  // Only the non-elevated wrapper creates feedback events. The elevated script never writes to the user staging area.
  const wrapper = `
    $security = [Security.AccessControl.EventWaitHandleSecurity]::new()
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $administrators = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    foreach ($principal in @($identity, $administrators)) {
      $rule = [Security.AccessControl.EventWaitHandleAccessRule]::new($principal, [Security.AccessControl.EventWaitHandleRights]::FullControl, 'Allow')
      $security.AddAccessRule($rule)
    }
    $status = @{}
    $seen = @{}
    foreach ($name in ${statuses.map(psQuote).join(',')}) {
      $created = $false
      $status[$name] = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, (${psQuote(signalPrefix)} + $name), [ref]$created, $security)
      if (!$created) { throw 'Update feedback already exists' }
    }
    try {
      $powershell = Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\\v1.0\\powershell.exe'
      $encoded = [Console]::ReadLine()
      if ($encoded -notmatch '^[A-Za-z0-9+/]{1,30000}={0,2}$') { throw 'Invalid elevated update command' }
      try {
        $process = Start-Process -FilePath $powershell -Verb RunAs -WindowStyle Hidden -PassThru -ArgumentList ('-NoLogo -NoProfile -NonInteractive -EncodedCommand ' + $encoded)
      } catch {
        if ($_.Exception.NativeErrorCode -eq 1223 -or $_.Exception.InnerException.NativeErrorCode -eq 1223) { [Console]::WriteLine('denied'); exit 0 }
        throw
      }
      [Console]::WriteLine('approved')
      do {
        foreach ($name in $status.Keys) {
          if (!$seen[$name] -and $status[$name].WaitOne(0)) {
            $seen[$name] = $true
            [Console]::WriteLine($name)
          }
        }
        if ($process.HasExited) { break }
        Start-Sleep -Milliseconds 200
      } while ($true)
      exit $process.ExitCode
    } finally {
      foreach ($handle in $status.Values) { $handle.Dispose() }
    }
  `
  const encoded = encodedScript(script)
  if (encoded.length > 30_000) throw new Error('Update script exceeds the Windows command limit')
  const child = runWindowsScript(wrapper)
  child.stderr.resume()
  child.stdin.on('error', () => undefined)
  child.stdin.end(encoded + '\n')
  const feedback = new Set<string>()
  let ended = false
  createInterface({ input: child.stdout }).on('line', line => feedback.add(line.trim()))
  child.once('error', () => { ended = true })
  child.once('close', () => { ended = true })
  function waitForFeedback(success: string, failure: string, timeout: number) {
    return waitFor(() => feedback.has(success) || feedback.has(failure) || ended, timeout, 'Windows installer timed out')
      .then(() => {
        if (feedback.has(success)) return true
        if (feedback.has(failure)) return false
        throw new Error('Windows installer helper exited')
      })
  }
  if (!await waitForFeedback('approved', 'denied', 5 * 60_000)) return null
  return {
    install: async () => {
      await marker(folder, 'admin-install')
      if (!await waitForFeedback('installed', 'install-failed', adminTimeout)) throw new Error('Elevated installation failed')
    },
    rollback: async () => {
      await marker(folder, 'admin-rollback')
      if (!await waitForFeedback('restored', 'restore-failed', adminTimeout)) throw new Error('Elevated rollback failed')
    },
    finish: async () => {
      await marker(folder, 'admin-commit')
      await waitFor(() => ended, 10_000, 'Windows installer helper remained open')
    }
  }
}

class UncertainInstallerState extends Error { }

async function runUserInstaller(script: string): Promise<void> {
  // Do not time out the PowerShell wrapper while a separate msiexec or NSIS
  // process can still be writing. Missing completion feedback requires recovery.
  const child = runWindowsScript(script)
  child.stderr.resume()
  child.stdin.end()
  let nativeActive = false
  createInterface({ input: child.stdout }).on('line', line => {
    if (line === 'native-starting') nativeActive = true
    if (line === 'native-finished') nativeActive = false
  })
  await new Promise<void>((resolve, reject) => {
    child.once('error', reject)
    child.once('close', code => {
      if (nativeActive) reject(new UncertainInstallerState('Installer completion could not be confirmed'))
      else if (code !== 0) reject(new Error('Windows installer failed'))
      else resolve()
    })
  })
}

function userInstallerJob(installation: Installation, next: PackageFile, previous: PackageFile): InstallerJob {
  const { install, rollback } = packageCommands(installation)
  const fixed = [invokeInstallerFunction,
    '$newPackage = ' + psQuote(next.path), '$oldPackage = ' + psQuote(previous.path),
    validatePackageScript('$newPackage', next), validatePackageScript('$oldPackage', previous)].join('\n')
  return {
    install: async () => { await runUserInstaller([fixed, assertPlainWindowsPath(installation.directory), install].join('\n')) },
    rollback: async () => { await runUserInstaller([fixed, assertPlainWindowsPath(installation.directory, true), rollback].join('\n')) },
    finish: async () => {}
  }
}

async function runHelper(id: string) {
  const folder = session(id)
  const request = await readRequest(id)
  const installation = await getInstallation(request.executable)
  if (installation.arch !== request.candidate.asset.arch || installation.kind !== request.candidate.asset.kind ||
    request.originalPid === process.pid || !running(request.originalPid) || request.currentVersion !== app.getVersion()) {
    throw new Error('Switcher update source has changed')
  }
  await waitFor(async () => {
    const reservation = await readReservation()
    return reservation?.id === request.id && reservation.helper === process.pid
  }, statusTimeout, 'Switcher did not reserve the installation')
  await verifyInstalledRegistration(installation, request.currentVersion, installation.kind === 'msi' ? installation.registration?.key : undefined)
  const ui = await updateWindow(request.candidate.version)
  await marker(folder, 'ready')
  const authorized = await waitFor(async () => !running(request.originalPid) || marked(folder, 'cancel'), 180_000, 'Switcher did not close')
    .then(async () => await marked(folder, 'install-authorized') && !await marked(folder, 'cancel'))
  if (!authorized) {
    await clearReservation(id)
    if (!running(request.originalPid)) await detached(installation.executable, [], installation.directory)
    ui.window.destroy()
    return
  }

  let rollbackFiles: (() => Promise<void>) | undefined
  let restoreData: (() => Promise<void>) | undefined
  let trial: ReturnType<typeof spawn> | undefined
  let job: InstallerJob | undefined
  let downloaded: Awaited<ReturnType<typeof downloadRelease>> | undefined
  let recoveryBytes = 0
  let healthy = false
  let closeReason = ''
  try {
    const baseline = await readBaseline(installation, request.currentVersion)
    const differential: Baseline | null = baseline?.map ? {
      installer: baseline.path, map: baseline.map, artifact: baseline.candidate.asset
    } : null

    let retained = baseline
    if (retained && installation.kind !== 'portable') {
      try { await verifyFile(retained.path, retained.candidate.asset) } catch { retained = null }
    }
    const previous = installation.kind === 'portable' ? null : (retained?.candidate ?? await recoveryCandidate(request, installation))
    const recoveryFile = previous && { candidate: previous, path: retained?.path ?? join(folder, 'recovery', previous.asset.name) }
    const next = { candidate: request.candidate, path: join(folder, 'download', request.candidate.asset.name) }
    if (installation.scope === 'machine' && recoveryFile) {
      if (installation.kind === 'nsis') {
        if (compareVersions(recoveryFile.candidate.version, '3.1.0') < 0) {
          throw new Error('A protected NSIS recovery package is unavailable for the previous version')
        }
        await invokeWindows(assertMachineNsisTarget(installation))
      }
      job = (await authorizeElevation(installation, next, recoveryFile, folder)) ?? undefined
      if (!job) {
        const { response } = await dialog.showMessageBox(ui.window, { type: 'question', message: ui.copy.uac,
          buttons: [ui.copy.retry, ui.copy.cancel], defaultId: 0, cancelId: 1 })
        if (response === 0) job = (await authorizeElevation(installation, next, recoveryFile, folder)) ?? undefined
      }
      if (!job) {
        await clearReservation(id)
        await detached(installation.executable, [], installation.directory)
        return
      }
    }

    restoreData = await snapshotSwitcherDatabase(join(dataRoot(), 'switcher-v3.db'), join(folder, 'previous.db'))
    if (recoveryFile && !retained) {
      const old = await downloadRelease(recoveryFile.candidate, join(folder, 'recovery'), null, ui.report)
      recoveryBytes = old.network
    }
    downloaded = await downloadRelease(request.candidate, join(folder, 'download'), differential, ui.report)
    await verifyFile(downloaded.destination, request.candidate.asset)
    ui.show(ui.copy.installing)

    let productCode: string | undefined
    if (installation.kind === 'portable') {
      const incoming = join(folder, 'portable')
      await invokeWindows(
        'Expand-Archive -LiteralPath ' + psQuote(downloaded.destination) + ' -DestinationPath ' + psQuote(incoming), 300_000)
      await verifyWindowsExecutable(join(incoming, executableName))
      await verifyWindowsExecutable(join(incoming, 'resources', 'backend', WORKER_EXECUTABLE))
      await marker(folder, 'installation-started')
      rollbackFiles = await replacePortableFiles(installation.directory, incoming, join(folder, 'old'))
    } else {
      if (!recoveryFile) throw new Error('The previous installer could not be prepared')
      await verifyFile(recoveryFile.path, recoveryFile.candidate.asset)
      await verifyWindowsExecutable(recoveryFile.path)
      await verifyWindowsExecutable(downloaded.destination)
      if (installation.kind === 'msi') {
        const oldCode = await verifyMsiIdentity(recoveryFile.path, installation, request.currentVersion)
        if (oldCode.toUpperCase() !== installation.registration?.key.toUpperCase()) throw new Error('The prior MSI does not match the registration')
        productCode = await verifyMsiIdentity(downloaded.destination, installation, request.candidate.version)
      }
      await copyOwnedFiles(installation.directory, join(folder, 'old'))
      const activeJob = job ?? userInstallerJob(installation, next, recoveryFile)
      job = activeJob
      await marker(folder, 'installation-started')
      rollbackFiles = () => activeJob.rollback()
      await activeJob.install()
    }

    ui.show(ui.copy.opening)
    await verifyInstalledRegistration(installation, request.candidate.version, productCode)
    await marker(folder, 'trial-ready')
    trial = await detachedChild(installation.executable, ['--switcher-update-result=' + id], installation.directory)
    await waitFor(async () => {
      if (hasExited(trial!)) throw new Error('Installed Switcher exited')
      const marker = join(folder, 'healthy')
      const stat = await present(marker)
      if (!stat?.isFile() || stat.size < 1 || stat.size > 12) return false
      return (await readFile(marker, 'utf8')).trim() === String(trial!.pid)
    }, 180_000, 'Installed Switcher did not open')
    healthy = true
  } catch (error) {
    closeReason = error instanceof Error ? error.message.slice(0, 300) : ''
    let restored = false
    try {
      if (error instanceof UncertainInstallerState) throw error
      if (trial && !hasExited(trial)) {
        trial.kill()
        await waitFor(() => hasExited(trial!), 15_000, 'Installed Switcher still open')
      }
      let recoveryError: unknown
      try { if (rollbackFiles) await rollbackFiles() } catch (error) { recoveryError = error }
      if (restoreData && trial) await restoreData()
      if (recoveryError) throw recoveryError
      await verifyInstalledRegistration(installation, request.currentVersion, installation.kind === 'msi' ? installation.registration?.key : undefined)
      await clearReservation(id)
      await detached(installation.executable, [], installation.directory)
      restored = true
    } finally {
      await dialog.showMessageBox(ui.window, { type: 'error', message: ui.copy.failed,
        detail: restored ? [closeReason, ui.copy.recovered].filter(Boolean).join('\n') : folder })
    }
    if (!restored) throw new Error('Update requires manual recovery')
  } finally {
    if (healthy) {
      // The new executable and profile database are healthy. Status and retained package
      // bookkeeping must never be able to roll the installation back after this point.
      await job?.finish().catch(() => undefined)
      if (downloaded) {
        const duplicatesKept = await countOlderRegistrations(installation, request.candidate.version).catch(() => null)
        const stats = { version: request.candidate.version, mode: downloaded.mode, downloaded: downloaded.network,
          recoveryBytes, reused: downloaded.reused, duplicatesKept }
        await writeFile(join(root(), 'last-result.json'), JSON.stringify(stats)).catch(() => undefined)
        await rememberBaseline(request, downloaded).catch(() => undefined)
      }
    }
    await marker(folder, 'admin-cancel').catch(() => undefined)
    if (!ui.window.isDestroyed()) ui.window.destroy()
  }
}

async function countOlderRegistrations(installation: Installation, version: string) {
  const rows = await getRegistrations()
  const otherRegistrations = new Set(rows.filter(row => {
    const current = versionFromRegistration(row.version)
    return current && compareVersions(current, version) < 0 &&
      row.directory.toLowerCase() !== installation.directory.toLowerCase()
  }).map(row => row.scope + ':' + row.key.toLowerCase()))
  // Native upgrade removes its own product. An unrelated uninstaller can erase
  // shared shortcut or startup entries, so a cross-scope copy needs separate review.
  return otherRegistrations.size
}


export function launchUpdateHelperIfRequested(): boolean {
  const id = getArg('--switcher-update-helper')
  if (id === undefined) return false
  if (!app.isPackaged || !validToken(id) || process.execPath.toLowerCase() !== join(session(id), 'helper', executableName).toLowerCase()) {
    app.exit(1)
    return true
  }
  app.setPath('userData', join(session(id), 'electron'))
  void app.whenReady().then(async () => {
    try {
      await runHelper(id)
      await marker(session(id), 'cleanup')
      await clearReservation(id)
      app.exit(0)
    } catch {
      // Leave recovery files in place when the installed database or binaries
      // could not be made consistent again.
      if (!await marked(session(id), 'installation-started').catch(() => false)) await clearReservation(id).catch(() => undefined)
      app.exit(1)
    }
  })
  return true
}

export async function acknowledgeUpdatedLaunch(): Promise<void> {
  const id = getArg('--switcher-update-result')
  if (!validToken(id)) throw new Error('Invalid update trial')
  const request = await readRequest(id)
  if ((await readReservation())?.id !== id || process.execPath.toLowerCase() !== request.executable.toLowerCase() ||
    app.getVersion() !== request.candidate.version || process.arch !== request.candidate.asset.arch) throw new Error('Unexpected update trial')
  await writeFile(join(session(id), 'healthy'), String(process.pid), { flag: 'wx' })
  // The helper is still executing from the session folder when it receives
  // the health result. Try cleanup after it releases its files.
  void (async () => {
    for (const delay of [1_000, 3_000, 10_000, 30_000, 60_000]) {
      await sleep(delay, undefined, { ref: false })
      await retryUpdateCleanup()
      if (!await present(session(id)).catch(() => null)) break
    }
  })()
}

export async function retryUpdateCleanup(): Promise<void> {
  if (!app.isPackaged) return
  try {
    if (await readReservation()) return
    await maintainBaselineCache(app.getVersion()).catch(() => undefined)
    for (const name of await readdir(root())) {
      const folder = join(root(), name)
      if (/^session-[a-f0-9]{32}$/.test(name) && await marked(folder, 'cleanup')) {
        await removeUpdateDirectory(root(), folder).catch(() => undefined)
      }
    }
  } catch { /* A pending cleanup will be retried at the next launch. */ }
}
