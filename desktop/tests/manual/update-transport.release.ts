import { createHash, generateKeyPairSync, sign } from 'node:crypto'
import { createReadStream } from 'node:fs'
import { mkdtemp, rm, stat, writeFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { basename, join, resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import { downloadRelease, type Candidate } from '../../src/main/release-download'
import { verifyFile, type Baseline, type UpdateRequest } from '../../src/main/update-differential'
import { assetName, PRODUCT_ID, verifyUpdateManifest, type UpdateAsset } from '../../src/main/update-manifest'

const previous = resolve(process.env.SWITCHER_TEST_PREVIOUS!)
const next = resolve(process.env.SWITCHER_TEST_NEXT!)
const work = resolve(process.env.SWITCHER_TEST_OUTPUT!)
const arch = process.env.SWITCHER_TEST_ARCH === 'ia32' ? 'ia32' : 'x64'
const format = process.env.SWITCHER_TEST_KIND
const kind = format === 'msi' || format === 'portable' ? format : 'nsis'
const target = { arch, kind } as const
const oldVersion = process.env.SWITCHER_TEST_OLD_VERSION!
const newVersion = process.env.SWITCHER_TEST_NEW_VERSION!

async function metadata(path: string) {
  const hash = createHash('sha256')
  for await (const bytes of createReadStream(path, { highWaterMark: 2 * 1024 ** 2 })) hash.update(bytes)
  return { name: basename(path), size: (await stat(path)).size, sha256: hash.digest('hex') }
}

async function run(mode: 'normal' | 'badRange' | 'badHash' | 'interruption' | 'wrongBase') {
  const newName = assetName(newVersion, target)
  const oldName = assetName(oldVersion, target)
  const oldInstaller = join(previous, oldName)
  const newInstaller = join(next, newName)
  const oldMap = join(previous, oldName + (process.env.SWITCHER_TEST_LEGACY_MAP === '1' ? '.blockmap' : '.range.blockmap'))
  const newMap = join(next, newName + '.range.blockmap')
  const fixture = await mkdtemp(join(work, 'range-test-'))
  let requests = 0
  let rangeRequests = 0
  const server = createServer((request, response) => {
    const fileName = request.url?.split('/').at(-1)
    if (fileName === newName + '.range.blockmap') {
      createReadStream(newMap).pipe(response)
    } else if (fileName === newName) {
      requests++
      const matches = /^bytes=(\d+)-(\d+)$/.exec(request.headers.range ?? '')
      if (matches) {
        rangeRequests++
        const start = Number(matches[1])
        const end = Number(matches[2])
        if (mode === 'badRange') return void response.writeHead(206, { 'content-range': 'bytes 0-0/1' }).end('x')
        if (mode === 'interruption') {
          response.writeHead(206, { 'content-range': `bytes ${start}-${end}/${newAsset.size}`, 'content-length': end - start + 1 })
          response.end()
          return
        }
        response.writeHead(206, { 'content-range': `bytes ${start}-${end}/${newAsset.size}`, 'content-length': end - start + 1 })
        if (mode === 'badHash') response.end(Buffer.alloc(end - start + 1))
        else createReadStream(newInstaller, { start, end }).pipe(response)
      } else {
        response.writeHead(200, { 'content-length': newAsset.size })
        createReadStream(newInstaller).pipe(response)
      }
    } else response.writeHead(404).end()
  })
  const newAsset: UpdateAsset = { ...target, ...await metadata(newInstaller), blockMap: await metadata(newMap) }
  const keys = generateKeyPairSync('ed25519')
  const payload = Buffer.from(JSON.stringify({ schema: 1, product: PRODUCT_ID, version: newVersion, artifacts: [newAsset] }))
  const envelope = { schema: 1 as const, keyId: 'loopback', payload: payload.toString('base64'), signature: sign(null, payload, keys.privateKey).toString('base64') }
  const [asset] = verifyUpdateManifest(envelope, newVersion, { id: 'loopback', key: keys.publicKey }).artifacts
  const candidate: Candidate = { version: newVersion, date: null, asset, envelope }
  const baseline: Baseline = { installer: oldInstaller, map: oldMap,
    artifact: { ...target, ...await metadata(oldInstaller), blockMap: await metadata(oldMap) } }
  if (mode === 'wrongBase') baseline.artifact.sha256 = '0'.repeat(64)
  try {
    await new Promise<void>((ok, fail) => { server.once('error', fail).listen(0, '127.0.0.1', ok) })
    const address = server.address()
    if (!address || typeof address === 'string') throw new Error('No local feed')
    const request: UpdateRequest = (url, headers) => fetch('http://127.0.0.1:' + address.port + new URL(url).pathname,
      { headers, redirect: 'error', signal: AbortSignal.timeout(60_000) })
    const result = await downloadRelease(candidate, fixture, baseline, () => undefined, request)
    await verifyFile(result.destination, newAsset)
    const evidence = { scenario: mode, kind, arch, previousVersion: oldVersion, version: newVersion,
      mode: result.mode, reused: result.reused, network: result.network, sha256: newAsset.sha256,
      artifactBytes: newAsset.size, requests, rangeRequests }
    await writeFile(join(work, [oldVersion, newVersion, kind, arch, mode].join('-') + '.json'), JSON.stringify(evidence, null, 2) + '\n')
    return { ...result, ranges: rangeRequests, contentBytes: newAsset.size }
  } finally {
    server.closeAllConnections()
    await new Promise<void>(ok => { server.close(() => ok()) })
    await rm(fixture, { recursive: true, force: true })
  }
}

describe('actual packaged files through a loopback update channel', () => {
  it('reconstructs the exact package or reports the actual savings fallback', async () => {
    const result = await run('normal')
    if (process.env.SWITCHER_TEST_REQUIRE_DELTA === '1') expect(result.mode).toBe('differential')
    if (result.mode === 'differential') expect(result.reused).toBeGreaterThan(result.contentBytes * 0.2)
  })
  for (const mode of ['badRange', 'badHash', 'interruption', 'wrongBase'] as const) {
    it('uses a verified full download after ' + mode, async () => {
      const result = await run(mode)
      expect(result.mode).toBe('full')
      expect(result.network).toBeGreaterThanOrEqual(result.contentBytes)
      if (mode === 'wrongBase') expect(result.ranges).toBe(0)
      else if (process.env.SWITCHER_TEST_REQUIRE_DELTA === '1') expect(result.ranges).toBeGreaterThan(0)
    })
  }
})
