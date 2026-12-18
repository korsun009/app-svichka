import { constants } from 'node:fs'
import * as fsPromises from 'node:fs/promises'
import { createRequire } from 'node:module'
import { join, resolve, relative, isAbsolute, posix } from 'node:path'
import { backup, DatabaseSync } from 'node:sqlite'
import { executableName } from './windows-installation'
import { WORKER_EXECUTABLE } from '../shared/branding'
import integrationFiles from '../shared/integration-files.json'

// Operate on app.asar itself throughout copy, rollback and cleanup. Other Electron
// code must still be able to read modules inside the running application's ASAR.
const { copyFile, lstat, mkdir, readdir, realpath, rename, rmdir, unlink, writeFile }: typeof fsPromises =
  process.versions.electron ? createRequire(import.meta.url)('original-fs').promises : fsPromises

const files = new Set([executableName, 'chrome_100_percent.pak', 'chrome_200_percent.pak', 'd3dcompiler_47.dll',
  'dxcompiler.dll', 'dxil.dll', 'ffmpeg.dll', 'icudtl.dat', 'libEGL.dll', 'libGLESv2.dll', 'LICENSE.electron.txt',
  'LICENSES.chromium.html', 'resources.pak', 'snapshot_blob.bin', 'v8_context_snapshot.bin', 'vk_swiftshader_icd.json',
  'vk_swiftshader.dll', 'vulkan-1.dll'])
const resources = new Set(['app-update.yml', 'app.asar', 'elevate.exe', 'LICENSE'])
const backend = new Set([WORKER_EXECUTABLE])
const ownershipMarker = '.switcher-owned'
const directories = new Set(['locales', 'resources', 'resources/backend'])
const integrations = new Set<string>()
for (const plugin of ['pi', 'paseo'] as const) {
  for (const name of [...integrationFiles.common, ...integrationFiles.metadata, ...integrationFiles[plugin]]) {
    const path = 'resources/integrations/' + plugin + '/' + name
    integrations.add(path)
    for (let dir = posix.dirname(path); dir !== '.'; dir = posix.dirname(dir)) directories.add(dir)
  }
}

export function ownedPortablePath(path: string): boolean {
  const normalized = path.replaceAll('\\', '/')
  if (integrations.has(normalized)) return true
  const parts = normalized.split('/')
  const [first, second, third] = parts
  if (parts.length === 1) return files.has(first)
  if (parts.length === 2 && first === 'locales') return /^[a-zA-Z0-9-]+\.pak$/.test(second)
  if (parts.length === 2 && first === 'resources') return resources.has(second)
  return parts.length === 3 && first === 'resources' && second === 'backend' && backend.has(third)
}

export async function checkedTree(root: string, rejectUnknown = false): Promise<string[]> {
  await assertUnlinkedDirectory(root)
  const listed: string[] = []
  const inspect = async (path: string) => {
    for (const entry of await readdir(join(root, path), { withFileTypes: true })) {
      const relativePath = join(path, entry.name)
      if (directories.has(relativePath.replaceAll('\\', '/'))) {
        if (!entry.isDirectory() || entry.isSymbolicLink()) throw new Error('Linked application directory')
        await inspect(relativePath)
      } else if (ownedPortablePath(relativePath)) {
        if (!entry.isFile() || entry.isSymbolicLink()) throw new Error('Linked application file')
        listed.push(relativePath)
      } else if (rejectUnknown) throw new Error('Unknown file in portable archive')
    }
  }
  await inspect('')
  if (!listed.includes(executableName) || !listed.includes(join('resources', 'app.asar'))) throw new Error('Incomplete Switcher files')
  return listed
}

export async function copyOwnedFiles(root: string, destination: string): Promise<void> {
  for (const name of await checkedTree(root)) {
    const output = join(destination, name)
    await mkdir(resolve(output, '..'), { recursive: true })
    await copyFile(join(root, name), output, constants.COPYFILE_EXCL)
  }
}

async function moveFile(from: string, to: string) {
  try { await rename(from, to) }
  catch (reason) {
    if ((reason as NodeJS.ErrnoException).code !== 'EXDEV') throw reason
    await copyFile(from, to, constants.COPYFILE_EXCL)
    try { await unlink(from) }
    catch (error) {
      await unlink(to)
      throw error
    }
  }
}

export async function replacePortableFiles(directory: string, incoming: string, backup: string): Promise<() => Promise<void>> {
  const old = await checkedTree(directory)
  const next = await checkedTree(incoming, true)
  const removed: string[] = []
  const added: string[] = []
  const rollback = async () => {
    while (added.length) {
      await unlink(join(directory, added.at(-1)!)).catch(error => { if (error.code !== 'ENOENT') throw error })
      added.pop()
    }
    while (removed.length) {
      const file = removed.at(-1)!
      await moveFile(join(backup, file), join(directory, file))
      removed.pop()
    }
  }
  try {
    for (const file of old) {
      const destination = join(backup, file)
      await mkdir(resolve(destination, '..'), { recursive: true })
      await moveFile(join(directory, file), destination)
      removed.push(file)
    }
    for (const file of next) {
      const destination = join(directory, file)
      await mkdir(resolve(destination, '..'), { recursive: true })
      await moveFile(join(incoming, file), destination)
      added.push(file)
    }
    return rollback
  } catch (error) {
    await rollback()
    throw error
  }
}

async function assertUnlinkedDirectory(path: string) {
  const last = await lstat(path)
  if (!last.isDirectory() || last.isSymbolicLink() || relative(resolve(path), await realpath(path))) {
    throw new Error('Linked update directory')
  }
}

export async function createOwnedUpdateDirectory(path: string) {
  await assertUnlinkedDirectory(resolve(path, '..'))
  await mkdir(path)
  await writeFile(join(path, ownershipMarker), '', { flag: 'wx' })
}

export async function removeUpdateDirectory(root: string, target: string): Promise<void> {
  const tail = relative(root, target)
  if (!tail || isAbsolute(tail) || !/^(session-[a-f0-9]{32}|base-[a-f0-9]{32})$/.test(tail)) throw new Error('Invalid update cleanup directory')
  const exists = await lstat(target).catch(error => { if (error.code === 'ENOENT') return null; throw error })
  if (!exists) return
  await assertUnlinkedDirectory(root)
  await assertUnlinkedDirectory(target)
  const marker = join(target, ownershipMarker)
  if (!(await lstat(marker)).isFile()) throw new Error('Unowned update cleanup directory')
  const entries: Array<{ path: string; directory: boolean }> = []
  const inspect = async (path: string) => {
    const stat = await lstat(path)
    if (stat.isSymbolicLink() || !stat.isDirectory() && !stat.isFile()) throw new Error('Linked update cleanup path')
    if (stat.isDirectory()) for (const entry of await readdir(path)) {
      const child = join(path, entry)
      if (child !== marker) await inspect(child)
    }
    entries.push({ path, directory: stat.isDirectory() })
  }
  await inspect(target)
  for (const entry of entries.slice(0, -1)) {
    if (entry.directory) await rmdir(entry.path)
    else await unlink(entry.path)
  }
  await unlink(marker)
  await rmdir(target).catch(async error => {
    // A locked/repopulated directory can be retried only while its ownership marker remains.
    await writeFile(marker, '', { flag: 'wx' }).catch(() => undefined)
    throw error
  })
}


export async function snapshotSwitcherDatabase(livePath: string, backupPath: string): Promise<() => Promise<void>> {
  await assertUnlinkedDirectory(resolve(livePath, '..'))
  await assertUnlinkedDirectory(resolve(backupPath, '..'))
  await assertOrdinaryDatabase(livePath)
  await writeFile(backupPath, '', { flag: 'wx' })
  await copySqlite(livePath, backupPath)
  validateSqlite(backupPath)
  return async () => {
    await assertOrdinaryDatabase(backupPath)
    // The destination already exists and belongs to Switcher. Online backup uses
    // SQLite's own locking and journal state, including changes stored in WAL.
    await assertOrdinaryDatabase(livePath)
    await copySqlite(backupPath, livePath)
    validateSqlite(livePath)
  }
}

async function assertOrdinaryDatabase(path: string) {
  const info = await lstat(path)
  if (!info.isFile() || info.isSymbolicLink()) throw new Error('Invalid Switcher database location')
}

async function copySqlite(sourcePath: string, destinationPath: string) {
  const source = new DatabaseSync(sourcePath, { readOnly: true })
  try { await backup(source, destinationPath) } finally { source.close() }
}

function validateSqlite(path: string) {
  const db = new DatabaseSync(path, { readOnly: true })
  try {
    if (db.prepare('PRAGMA quick_check').get()?.quick_check !== 'ok') throw new Error('Invalid Switcher database backup')
  } finally { db.close() }
}
