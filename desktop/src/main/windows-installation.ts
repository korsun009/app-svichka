import { execFile, spawn } from 'node:child_process'
import { promisify } from 'node:util'
import { win32 } from 'node:path'
import { validVersion, type InstallationTarget } from './update-manifest'
import { APP_EXECUTABLE } from '../shared/branding'

const execute = promisify(execFile)
export const executableName = APP_EXECUTABLE
const legacyExecutable = 'Codex Account Switcher.exe'
const uninstallerName = 'Uninstall ' + executableName
const legacyUninstaller = 'Uninstall ' + legacyExecutable
export const nsisProduct = '46496e38-c773-566c-b0c4-a8505306ddae'
export const electronMsiUpgradeCode = '{4E461122-A598-5797-8884-96D6C5654847}'
const legacyMsiUpgradeCodes = ['{43ACA8E6-AFE3-484D-952B-C548B82E097F}', '{6406A026-015F-4404-A010-9ADB294E6178}']
const guid = /^\{[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}\}$/i
const systemRoot = process.env.SystemRoot || 'C:\\Windows'
const powerShell = win32.join(systemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
export const psQuote = (value: string) => "'" + value.replaceAll("'", "''") + "'"

export function encodedScript(script: string) {
  return Buffer.from("$ErrorActionPreference='Stop';$env:PSModulePath=[IO.Path]::Combine($PSHOME,'Modules');" +
    '[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);' + script,
    'utf16le').toString('base64')
}

function scriptArguments(script: string) {
  return ['-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand', encodedScript(script)]
}

export function invokeWindows(script: string, timeout = 45_000) {
  return execute(powerShell, scriptArguments(script), { windowsHide: true, timeout, maxBuffer: 1024 ** 2 })
}

export function runWindowsScript(script: string) {
  return spawn(powerShell, scriptArguments(script), { windowsHide: true })
}

export const verifiedPublisher = 'SignPath Foundation'

export function assertWindowsSignature(path: string, allowNotSigned = false) {
  const invalid = "$signature.Status -ne 'Valid' -or $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -cne " +
    psQuote(verifiedPublisher)
  return [
    '$signature = Get-AuthenticodeSignature -LiteralPath ' + path,
    'if (' + (allowNotSigned ? "$signature.Status -ne 'NotSigned' -and (" + invalid + ')' : invalid) +
      ") { throw 'Invalid Authenticode signature' }"
  ].join('\n')
}

export function verifyWindowsExecutable(path: string, allowNotSigned = false): Promise<unknown> {
  return invokeWindows(assertWindowsSignature(psQuote(path), allowNotSigned))
}

export interface RegistryEntry {
  key: string
  directory: string
  scope: 'user' | 'machine'
  msi: boolean
  version?: string
  upgradeCode?: string
  uninstaller?: string
}
export interface Installation extends InstallationTarget {
  directory: string
  scope: 'user' | 'machine'
  executable: string
  registration?: RegistryEntry
}

function drivePath(value: string) {
  return /^[a-z]:\\/i.test(value) && value.slice(3).split('\\').every(part =>
    !part || !/[<>:"|?*\x00-\x1f/]/.test(part) && !/[ .]$/.test(part))
}

function normalizeBase(value: string) { return win32.resolve(value).toLowerCase() }
function same(a: string, b: string) { return normalizeBase(a) === normalizeBase(b) }
function contains(root: string, child: string) { return same(root, child) || normalizeBase(child).startsWith(normalizeBase(root) + '\\') }
function knownNsis(key: string) { return key.replace(/^\{|\}$/g, '').toLowerCase() === nsisProduct }

export function versionFromRegistration(value: string | undefined): string | null {
  if (!value) return null
  const stripped = value.endsWith('.0') ? value.slice(0, -2) : ''
  if (validVersion(value)) return value
  return validVersion(stripped) ? stripped : null
}

function currentRow(rows: RegistryEntry[], directory: string): RegistryEntry | undefined {
  const matching = rows.filter(row => row.directory && drivePath(row.directory) && same(row.directory, directory))
  const unique = new Map(matching.map(row => [row.scope + ':' + row.key.toLowerCase(), row]))
  if (unique.size > 1) throw new Error('Ambiguous Switcher installation')
  const row = unique.values().next().value
  if (!row) return
  if (row.msi && (!guid.test(row.key) || row.upgradeCode?.toUpperCase() !== electronMsiUpgradeCode) ||
    !row.msi && !knownNsis(row.key)) throw new Error('Unsupported Switcher installer registration')
  const conflicts = rows.some(other => row.scope === other.scope &&
    (row.msi ? other.msi && other.upgradeCode?.toUpperCase() === electronMsiUpgradeCode
      : !other.msi && knownNsis(other.key)) &&
    (other.key.toLowerCase() !== row.key.toLowerCase() || !same(other.directory, row.directory)))
  if (conflicts) throw new Error('The installer could replace another Switcher registration')
  return row
}

export function identifyInstallation(executable: string, arch: NodeJS.Architecture, rows: RegistryEntry[]): Installation {
  if (arch !== 'x64' && arch !== 'ia32') throw new Error('Unsupported Switcher architecture')
  if (!drivePath(executable) || win32.basename(executable).toLowerCase() !== executableName.toLowerCase()) {
    throw new Error('Unsupported Switcher executable')
  }
  const directory = win32.dirname(executable)
  if (directory === win32.parse(directory).root) throw new Error('Unsafe installation root')
  const registration = currentRow(rows, directory)
  const protectedRoots = [process.env.ProgramFiles, process.env['ProgramFiles(x86)'], systemRoot]
  if (!registration && (protectedRoots.some(root => root && drivePath(root) && contains(root, directory)) ||
    /(?:^|\\)program files(?: \(x86\))?(?:\\|$)/i.test(directory))) throw new Error('Unregistered protected installation')
  return { arch, directory, executable, scope: registration?.scope ?? 'user',
    kind: registration ? registration.msi ? 'msi' : 'nsis' : 'portable', registration }
}

export const msiInstallationPathProbe = String.raw`
    function Read-InstallationPath([string]$product) {
      try {
        $path = [string]$installer.ProductInfo($product, 'InstallLocation')
        if ($path) { return $path }
      } catch { }
      try {
        # Only read the cached package's component identity. Use an original signed MSI for installation.
        $cached = [string]$installer.ProductInfo($product, 'LocalPackage')
        $db = $installer.OpenDatabase($cached, 0)
        $quote = [char]96
        $view = $db.OpenView('SELECT ' + $quote + 'File' + $quote + ',' + $quote + 'Component_' + $quote + ' FROM ' + $quote + 'File' + $quote)
        [void]$view.Execute()
        $component = $null
        while ($record = $view.Fetch()) {
          if ($record.StringData(1) -eq 'mainExecutable') { $component = $record.StringData(2); break }
        }
        [void]$view.Close()
        if (!$component) { return }
        $view = $db.OpenView('SELECT ' + $quote + 'Component' + $quote + ',' + $quote + 'ComponentId' + $quote + ' FROM ' + $quote + 'Component' + $quote)
        [void]$view.Execute()
        while ($record = $view.Fetch()) {
          if ($record.StringData(1) -eq $component) {
            $path = [string]$installer.ComponentPath($product, $record.StringData(2))
            if ($path -and [IO.Path]::GetFileName($path) -iin @('${executableName}', '${legacyExecutable}')) { return [IO.Path]::GetDirectoryName($path) }
            break
          }
        }
        [void]$view.Close()
      } catch { }
    }
`

export async function getRegistrations(): Promise<RegistryEntry[]> {
  const msiCodes = [electronMsiUpgradeCode, ...legacyMsiUpgradeCodes].map(psQuote).join(',')
  const { stdout } = await invokeWindows(String.raw`
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $productCodes = @{}
    foreach ($upgradeCode in ${msiCodes}) {
      $related = $installer.RelatedProducts($upgradeCode)
      foreach ($product in $related) { $productCodes[[string]$product] = $upgradeCode }
    }

    ${msiInstallationPathProbe}

    $rows = foreach ($scope in 'user', 'machine') {
      $hive = if ($scope -eq 'machine') { 'LocalMachine' } else { 'CurrentUser' }
      foreach ($view in 'Registry32', 'Registry64') {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view)
        $uninstall = $base.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Uninstall')
        if ($null -eq $uninstall) { $base.Dispose(); continue }
        try {
          foreach ($keyName in $uninstall.GetSubKeyNames()) {
            $key = $uninstall.OpenSubKey($keyName)
            if ($null -eq $key) { continue }
            try {
              $name = [string]$key.GetValue('DisplayName')
              $nsis = $keyName.Trim('{}') -eq '${nsisProduct}'
              $msi = $key.GetValue('WindowsInstaller') -eq 1 -and $keyName -match '^\{[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\}$'
              if (!$nsis -and (!$msi -or (!$productCodes.ContainsKey($keyName) -and $name -notmatch '^(Svichka|Codex Account Switcher)( [0-9].*)?$'))) { continue }
              $location = [string]$key.GetValue('InstallLocation')
              if ($msi -and !$location) { $location = Read-InstallationPath $keyName }
              $uninstallerPath = $null
              if ($nsis) {
                $uninstaller = [string]$key.GetValue('UninstallString')
                if ($uninstaller -match '^"([^"]+)"(?: /(?:allusers|currentuser))?$' -and
                    [IO.Path]::GetFileName($Matches[1]) -iin @('${uninstallerName}', '${legacyUninstaller}')) {
                  $uninstallerPath = $Matches[1]
                  if (!$location) { $location = [IO.Path]::GetDirectoryName($uninstallerPath) }
                }
              }
              if ($location) {
                [pscustomobject]@{ key=$keyName; directory=$location.Trim('"'); scope=$scope; msi=$msi;
                  version=[string]$key.GetValue('DisplayVersion'); upgradeCode=$productCodes[$keyName]; uninstaller=$uninstallerPath }
              } elseif ($msi -and $productCodes[$keyName] -eq '${electronMsiUpgradeCode}') {
                throw 'Cannot establish the registered Switcher MSI installation path'
              }
            } finally { $key.Dispose() }
          }
        } finally { $uninstall.Dispose(); $base.Dispose() }
      }
    }
    ConvertTo-Json -InputObject @($rows) -Compress
`)
  return JSON.parse(stdout.trim()) as RegistryEntry[]
}

export async function getInstallation(executable = process.execPath): Promise<Installation> {
  return identifyInstallation(executable, process.arch, await getRegistrations())
}

export function installerArguments(installation: Installation, downloaded: string): string {
  if (installation.kind === 'portable') throw new Error('Unexpected installer type')
  const path = installation.directory
  if (!drivePath(path) || !drivePath(downloaded)) throw new Error('Invalid installer path')
  // NSIS requires /D=path to be the final, unquoted argument even when the path contains spaces.
  if (installation.kind === 'nsis') {
    const scope = installation.scope === 'machine' ? '/allusers' : '/currentuser'
    return '/S --updated ' + scope + ' /D=' + path
  }
  const scope = installation.scope === 'machine' ? 'ALLUSERS=1 MSIINSTALLPERUSER=""' : 'ALLUSERS=2 MSIINSTALLPERUSER=1'
  return '/i "' + downloaded + '" /qn /norestart ' + scope + ' APPLICATIONFOLDER="' + path + '"'
}

export function msiRemovalArguments(packagePath: string): string {
  if (!drivePath(packagePath) || !packagePath.toLowerCase().endsWith('.msi')) throw new Error('Invalid rollback MSI package')
  return '/x "' + packagePath + '" /qn /norestart SWITCHERUPDATEROLLBACK=1'
}

export const plainWindowsPathProbe = [
  'function Assert-PlainSwitcherPath([string]$path, [switch]$AllowMissingLeaf) {',
  '  if ($AllowMissingLeaf -and !(Test-Path -LiteralPath $path)) { $path = [IO.Path]::GetDirectoryName($path) }',
  '  while ($path) {',
  '    $checkedItem = Get-Item -LiteralPath $path -Force',
  '    if ($checkedItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked update destination" }',
  '    $path = [IO.Path]::GetDirectoryName($path)',
  '  }',
  '}'
].join('\n')

export function quotedWindowsPath(path: string) {
  if (!drivePath(path)) throw new Error('Unsafe update destination')
  return psQuote(path)
}

export function plainWindowsPathCommand(path: string, allowMissingLeaf = false) {
  return 'Assert-PlainSwitcherPath ' + quotedWindowsPath(path) + (allowMissingLeaf ? ' -AllowMissingLeaf' : '')
}

export function assertPlainWindowsPath(path: string, allowMissingLeaf = false) {
  return plainWindowsPathProbe + '\n' + plainWindowsPathCommand(path, allowMissingLeaf)
}

export const msiProbeFunction = String.raw`
function Get-SwitcherMsiIdentity([string]$package) {
  $installer = New-Object -ComObject WindowsInstaller.Installer
  $database = $installer.OpenDatabase($package, 0)
  $quote = [char]96
  $view = $database.OpenView('SELECT ' + $quote + 'Property' + $quote + ',' + $quote + 'Value' + $quote + ' FROM ' + $quote + 'Property' + $quote)
  [void]$view.Execute()
  $fields = @{}
  while ($record = $view.Fetch()) { $fields[$record.StringData(1)] = $record.StringData(2) }
  [void]$view.Close()
  $summary = $database.SummaryInformation(0)
  return [pscustomobject]@{ code=$fields.ProductCode; upgradeCode=$fields.UpgradeCode;
    version=$fields.ProductVersion; arch=(([string]$summary.Property(7)) -split ';')[0] }
}
`

export async function verifyMsiIdentity(path: string, installation: Installation, version: string): Promise<string> {
  const { stdout } = await invokeWindows(msiProbeFunction + '\nGet-SwitcherMsiIdentity ' + psQuote(path) + ' | ConvertTo-Json -Compress')
  const identity = JSON.parse(stdout.trim())
  if (identity.upgradeCode?.toUpperCase() !== electronMsiUpgradeCode || !guid.test(identity.code) ||
    versionFromRegistration(identity.version) !== version ||
    identity.arch?.toLowerCase() !== (installation.arch === 'x64' ? 'x64' : 'intel')) {
    throw new Error('Windows Installer package does not match the Switcher installation')
  }
  return identity.code
}

export async function verifyInstalledRegistration(installation: Installation, version: string, msiCode?: string) {
  if (installation.kind !== 'portable') {
    const updated = await getInstallation(installation.executable)
    if (updated.kind !== installation.kind || updated.scope !== installation.scope ||
      versionFromRegistration(updated.registration?.version) !== version ||
      (msiCode !== undefined && updated.registration?.key.toUpperCase() !== msiCode.toUpperCase())) {
      throw new Error('The installer did not preserve its registration')
    }
  }
  const { stdout } = await invokeWindows('(Get-Item -LiteralPath ' + psQuote(installation.executable) + ').VersionInfo.ProductVersion')
  if (versionFromRegistration(stdout.trim()) !== version) throw new Error('The Switcher executable version did not match')
}


export function machineNsisPermissionsProbe(installation: Installation): string {
  const uninstaller = installation.registration?.uninstaller
  if (!uninstaller || !drivePath(uninstaller) ||
      ![uninstallerName, legacyUninstaller].some(name => same(uninstaller, win32.join(installation.directory, name)))) {
    throw new Error('Cannot verify the registered machine uninstaller')
  }
  // A machine NSIS upgrade may run its registered uninstaller with elevation.
  // Reject local paths where a regular user could replace it or an ancestor.
  return [
    '$targetUninstaller = ' + quotedWindowsPath(uninstaller),
    '$checkedPath = $targetUninstaller',
    '$trustedOwners = @("S-1-5-18", "S-1-5-32-544", "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")',
    '$baseRights = [Security.AccessControl.FileSystemRights]::Delete -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor [Security.AccessControl.FileSystemRights]::ChangePermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership -bor [Security.AccessControl.FileSystemRights]::WriteAttributes -bor [Security.AccessControl.FileSystemRights]::WriteExtendedAttributes',
    '$writeRights = $baseRights -bor [Security.AccessControl.FileSystemRights]::WriteData -bor [Security.AccessControl.FileSystemRights]::AppendData',
    '$pathLevels = 0',
    'while ($checkedPath) {',
    '  if (Test-Path -LiteralPath $checkedPath) {',
    '    $acl = Get-Acl -LiteralPath $checkedPath',
    '    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trustedOwners) { throw "Machine installation ownership is unsafe" }',
    '    $rights = if ($pathLevels -lt 2) { $writeRights } else { $baseRights }',
    '    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {',
    '      if ($rule.AccessControlType -eq "Allow" -and $rule.IdentityReference.Value -notin $trustedOwners -and',
    '          !($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and',
    '          ($rule.FileSystemRights -band $rights)) { throw "Machine installation path is writable by a regular user" }',
    '    }',
    '  }',
    '  $checkedPath = [IO.Path]::GetDirectoryName($checkedPath)',
    '  $pathLevels += 1',
    '}'
  ].join('\n')
}

export function machineNsisTargetProbe(installation: Installation, oldHashes: string[] = [], newHashes: string[] = []): string {
  if (installation.kind !== 'nsis' || installation.scope !== 'machine') {
    return 'function Assert-SwitcherNsisTarget([switch]$Recovering) {}'
  }
  const aclCheck = [
    'function Assert-SwitcherNsisTarget([switch]$Recovering) {',
    machineNsisPermissionsProbe(installation),
    'if (Test-Path -LiteralPath $targetUninstaller) {',
    'Assert-PlainSwitcherPath $targetUninstaller',
    assertWindowsSignature('$targetUninstaller', Boolean(oldHashes.length || newHashes.length)),
    "if ($signature.Status -eq 'NotSigned') {",
    '  $trustedHashes = @(' + oldHashes.map(psQuote).join(',') + ')',
    '  if ($Recovering) { $trustedHashes += @(' + newHashes.filter(hash => !oldHashes.includes(hash)).map(psQuote).join(',') + ') }',
    "  if ((Get-FileHash -LiteralPath $targetUninstaller -Algorithm SHA256).Hash -notin $trustedHashes) { throw 'Unknown machine uninstaller' }",
    '}',
    '} elseif (!$Recovering) { throw "The machine uninstaller is missing" }',
    '}'
  ]
  return aclCheck.join('\n')
}

export function assertMachineNsisTarget(installation: Installation, oldHashes?: string[]) {
  return [plainWindowsPathProbe, machineNsisTargetProbe(installation, oldHashes), 'Assert-SwitcherNsisTarget'].join('\n')
}
