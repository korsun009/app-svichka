import { createHash, createPrivateKey, createPublicKey, sign } from 'node:crypto'
import { createReadStream } from 'node:fs'
import { readFile, stat, writeFile } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { basename, join, resolve } from 'node:path'
import { gunzipSync } from 'node:zlib'

const [stageDesktop, releaseDirectory, version, mode, digestDirectory = releaseDirectory] = process.argv.slice(2)
if (!stageDesktop || !releaseDirectory || !/^\d+\.\d+\.\d+$/.test(version) || !['maps', 'sign', 'sign-unsigned'].includes(mode)) {
  throw new Error('Usage: make-switcher-update.mjs desktop release-dir version maps|sign|sign-unsigned [uninstaller-digest-dir]')
}
let buildBlockMap
if (mode === 'maps') {
  const requireDesktop = createRequire(resolve(stageDesktop, 'package.json'))
  const requireBuilder = createRequire(requireDesktop.resolve('electron-builder/package.json'))
  buildBlockMap = requireBuilder('app-builder-lib/out/targets/blockmap/blockmap.js').buildBlockMap
}

async function uninstallerHash(suffix) {
  const name = `Svichka-${version}-${suffix}Setup.__uninstaller.exe.verify.exe`
  return (await metadata(join(digestDirectory, name))).sha256
}

async function metadata(path) {
  const hash = createHash('sha256')
  for await (const bytes of createReadStream(path, { highWaterMark: 2 * 1024 ** 2 })) hash.update(bytes)
  return { name: basename(path), size: (await stat(path)).size, sha256: hash.digest('hex') }
}

function usableMap(bytes, size) {
  try {
    if (bytes.length > 2 * 1024 ** 2) return false
    const { version, files } = JSON.parse(gunzipSync(bytes, { maxOutputLength: 16 * 1024 ** 2 }).toString('utf8'))
    if (version !== '2' || files.length !== 1 || files[0].name !== 'file' || files[0].offset !== 0) return false
    const { sizes, checksums } = files[0]
    return sizes.length === checksums.length && sizes.length <= 65_536 &&
      sizes.every(item => Number.isSafeInteger(item) && item > 0 && item <= 4 * 1024 ** 2) &&
      checksums.every(item => /^[A-Za-z0-9+/]{20,88}={0,2}$/.test(item)) && sizes.reduce((total, part) => total + part, 0) === size
  } catch { return false }
}
const artifacts = []
for (const arch of ['x64', 'ia32']) {
  for (const [kind, suffix] of [['nsis', 'Setup.exe'], ['msi', 'Setup.msi'], ['portable', 'Portable.zip']]) {
    const file = join(releaseDirectory, `Svichka-${version}-${arch}-${suffix}`)
    const map = file + '.range.blockmap'
    const artifact = { kind, arch, ...await metadata(file) }
    if (kind === 'nsis' && mode === 'sign-unsigned') {
      artifact.uninstallerHashes = [...new Set([await uninstallerHash(arch + '-'), await uninstallerHash('')])]
    }
    try {
      if (mode === 'maps') await buildBlockMap(file, 'gzip', map)
      if (usableMap(await readFile(map), artifact.size)) artifact.blockMap = await metadata(map)
    } catch (error) {
      if (kind === 'nsis') throw error
      // Format/packager advertises no delta whenever a usable map cannot be emitted.
    }
    artifacts.push(artifact)
  }
}

if (mode !== 'maps') {
  let encoded = ''
  for await (const value of process.stdin) encoded += value.toString('utf8')
  const privateBytes = Buffer.from(encoded.trim(), 'base64')
  encoded = ''
  try {
    const key = createPrivateKey({ key: privateBytes, format: 'der', type: 'pkcs8' })
    const expected = 'MCowBQYDK2VwAyEAWUhzfapbaushFQMJAWWnOVd2rK9/XIxfbAyxwY3LVhI='
    if (createPublicKey(key).export({ type: 'spki', format: 'der' }).toString('base64') !== expected) {
      throw new Error('Wrong release manifest signing identity')
    }
    const payload = Buffer.from(JSON.stringify({ schema: mode === 'sign' ? 1 : 2, product: 'app.codexaccountswitcher.desktop', version, artifacts }))
    const envelope = { schema: 1, keyId: 'switcher-2026-01', payload: payload.toString('base64'),
      signature: sign(null, payload, key).toString('base64') }
    await writeFile(join(releaseDirectory, 'switcher-updates.json'), JSON.stringify(envelope) + '\n')
  } finally { privateBytes.fill(0) }
}
process.stdout.write(JSON.stringify(artifacts) + '\n')
