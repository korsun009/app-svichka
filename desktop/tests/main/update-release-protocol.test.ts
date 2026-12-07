import { createHash, generateKeyPairSync, sign } from 'node:crypto'
import { gzipSync } from 'node:zlib'
import { describe, expect, it } from 'vitest'
import { assetName, verifyUpdateManifest } from '../../src/main/update-manifest'
import { createBlockPlan, decodeBlockMap, downloadRange } from '../../src/main/update-differential'

const keys = generateKeyPairSync('ed25519')
const trust = { id: 'test', key: keys.publicKey }
const arch = 'x64' as const
const kind = 'nsis' as const
const artifact = { kind, arch, name: assetName('3.1.0', { kind, arch }), size: 200, sha256: 'a'.repeat(64) }
const manifest = { schema: 1, product: 'app.codexaccountswitcher.desktop', version: '3.1.0', artifacts: [artifact] }
function envelope(input: unknown) {
  const payload = Buffer.from(JSON.stringify(input))
  return { schema: 1, keyId: trust.id, payload: payload.toString('base64'), signature: sign(null, payload, keys.privateKey).toString('base64') }
}
const a = createHash('sha256').update('a').digest('base64')
const b = createHash('sha256').update('b').digest('base64')
const c = createHash('sha256').update('c').digest('base64')
const map = (checksums: string[]) => gzipSync(JSON.stringify({ version: '2', files: [{ name: 'file', offset: 0, sizes: checksums.map(() => 3), checksums }] }))

describe('signed update metadata', () => {
  it('signs the final x64 and x86 artifacts and machine uninstallers with the independent release key', async () => {
    const { spawnSync } = await import('node:child_process')
    const { mkdtemp, readFile, writeFile, rm } = await import('node:fs/promises')
    const { tmpdir } = await import('node:os')
    const { resolve, join } = await import('node:path')
    const dir = await mkdtemp(join(tmpdir(), 'switcher-metadata-'))
    const version = '4.1.0'
    try {
      // Only a temporary copy of the publisher trusts this fixture's key.
      const source = await readFile(resolve(__dirname, '../../../scripts/make-switcher-update.mjs'), 'utf8')
      const { TRUST } = await import('../../src/main/update-manifest')
      const spki = (key: typeof keys.publicKey) => key.export({ format: 'der', type: 'spki' }).toString('base64')
      const script = join(dir, 'publisher.mjs')
      await writeFile(script, source.replace(spki(TRUST.key), spki(keys.publicKey)))
      const input = keys.privateKey.export({ format: 'der', type: 'pkcs8' }).toString('base64')
      for (const [index, suffix] of ['', 'x64-', 'ia32-'].entries()) {
        await writeFile(join(dir, `Svichka-${version}-${suffix}Setup.__uninstaller.exe.verify.exe`), String(index))
      }
      for (const arch of ['x64', 'ia32'] as const) {
        for (const kind of ['portable', 'msi', 'nsis'] as const) {
          const name = assetName(version, { kind, arch })
          await writeFile(join(dir, name), 'fixture')
          if (kind === 'nsis') await writeFile(join(dir, name + '.range.blockmap'), map([a, b]))
        }
      }
      const run = (key: string) => spawnSync(process.execPath, [script, dir, dir, version, 'sign-unsigned'], { input: key, encoding: 'utf8' })
      const other = generateKeyPairSync('ed25519').privateKey.export({ format: 'der', type: 'pkcs8' }).toString('base64')
      expect(run(other).status).not.toBe(0)
      const signed = run(input)
      expect(signed.status, signed.stderr).toBe(0)
      const envelope = JSON.parse(await readFile(join(dir, 'switcher-updates.json'), 'utf8'))
      const manifest = verifyUpdateManifest(envelope, version, { id: TRUST.id, key: keys.publicKey })
      expect(manifest.artifacts).toHaveLength(6)
      for (const asset of manifest.artifacts) {
        expect(asset).toMatchObject({ allowNotSigned: true, size: 7, sha256: createHash('sha256').update('fixture').digest('hex') })
        if (asset.kind === 'nsis') expect(asset.uninstallerHashes).toEqual([asset.arch === 'x64' ? '1' : '2', '0']
          .map(bytes => createHash('sha256').update(bytes).digest('hex')))
      }
    } finally { await rm(dir, { recursive: true, force: true }) }
  })
  it('requires an authenticated schema 2 to accept a package without Authenticode', () => {
    const hashes = ['1'.repeat(64), '2'.repeat(64)]
    const nsis = { ...artifact, uninstallerHashes: hashes }
    const signed = envelope({ ...manifest, schema: 2, artifacts: [nsis] })
    expect(verifyUpdateManifest(signed, manifest.version, trust).artifacts[0])
      .toMatchObject({ allowNotSigned: true, uninstallerHashes: hashes })
    expect(verifyUpdateManifest(envelope({ ...manifest, artifacts: [{ ...nsis, allowNotSigned: true }] }),
      manifest.version, trust).artifacts[0]).not.toHaveProperty('allowNotSigned')
    for (const invalid of [undefined, [], ['not a digest'], Array(4).fill(hashes[0])]) {
      expect(() => verifyUpdateManifest(envelope({ ...manifest, schema: 2, artifacts: [{ ...artifact, uninstallerHashes: invalid }] }),
        manifest.version, trust)).toThrow()
    }
    expect(() => verifyUpdateManifest({ ...signed, signature: Buffer.alloc(64).toString('base64') }, manifest.version, trust)).toThrow()
  })
  it('accepts the pinned key and exact type, architecture and tag', () => {
    expect(verifyUpdateManifest(envelope(manifest), '3.1.0', trust).artifacts).toEqual([artifact])
    expect(() => verifyUpdateManifest(envelope(manifest), '3.2.0', trust)).toThrow()
  })
  it('keeps the previous filenames for rollback and requires Svichka names for new versions', () => {
    expect(assetName('3.1.1', { kind: 'msi', arch: 'x64' })).toBe('Codex-Account-Switcher-3.1.1-x64-Setup.msi')
    const version = '3.1.2'
    const renamed = { ...artifact, name: 'Svichka-3.1.2-x64-Setup.exe' }
    expect(verifyUpdateManifest(envelope({ ...manifest, version, artifacts: [renamed] }), version, trust).artifacts).toEqual([renamed])
    const obsolete = { ...renamed, name: 'Codex-Account-Switcher-3.1.2-x64-Setup.exe' }
    expect(() => verifyUpdateManifest(envelope({ ...manifest, version, artifacts: [obsolete] }), version, trust)).toThrow('Invalid update asset')
  })
  it('rejects traversal, duplicate artifacts, wrong product and a tampered signature', () => {
    expect(() => verifyUpdateManifest(envelope({ ...manifest, artifacts: [{ ...artifact, name: '../update.exe' }] }), '3.1.0', trust)).toThrow()
    expect(() => verifyUpdateManifest(envelope({ ...manifest, artifacts: [artifact, artifact] }), '3.1.0', trust)).toThrow()
    expect(() => verifyUpdateManifest(envelope({ ...manifest, product: 'different-app' }), '3.1.0', trust)).toThrow()
    expect(() => verifyUpdateManifest({ ...envelope(manifest), signature: Buffer.alloc(64).toString('base64') }, '3.1.0', trust)).toThrow()
  })
})

describe('differential transport', () => {
  it('reuses matching blocks even after a move and builds a bounded download plan', () => {
    expect(createBlockPlan(decodeBlockMap(map([a, b, a]), 9), decodeBlockMap(map([b, c, a]), 9))).toMatchObject({ downloaded: 3, reused: 6 })
    expect(() => decodeBlockMap(map([a, b]), 9)).toThrow()
    expect(() => createBlockPlan(decodeBlockMap(map([a]), 3), decodeBlockMap(map([b]), 3))).toThrow()
  })
  it('requires an exact 206 range and rejects encoding, wrong offsets and truncation', async () => {
    const reply = (body: string, headers: HeadersInit = { 'content-range': 'bytes 2-4/9' }, status = 206) =>
      async () => new Response(body, { status, headers })
    await expect(downloadRange(reply('abc'), 'https://updates.test/item', 2, 4, 9)).resolves.toEqual(Buffer.from('abc'))
    await expect(downloadRange(reply('abc', { 'content-range': 'bytes 1-3/9' }), 'https://updates.test/item', 2, 4, 9)).rejects.toThrow()
    await expect(downloadRange(reply('abc', { 'content-range': 'bytes 2-4/9', 'content-encoding': 'gzip' }), 'https://updates.test/item', 2, 4, 9)).rejects.toThrow()
    await expect(downloadRange(reply('ab'), 'https://updates.test/item', 2, 4, 9)).rejects.toThrow()
    await expect(downloadRange(reply('abc', {}, 200), 'https://updates.test/item', 2, 4, 9)).rejects.toThrow()
  })
})

describe('release discovery and recovery after network failures', () => {
  it('uses the new repository for compatibility reports, the catalog and update assets', async () => {
    const { compatibilityIssuesUrl, githubAsset, readCompatibilityCatalog, releasePage } = await import('../../src/main/release-download')
    expect(compatibilityIssuesUrl).toBe('https://github.com/korsun009/app-svichka/issues')
    expect(releasePage).toBe('https://github.com/korsun009/app-svichka/releases')
    expect(githubAsset('3.1.1', 'switcher-updates.json'))
      .toBe('https://github.com/korsun009/app-svichka/releases/download/v3.1.1/switcher-updates.json')
    await expect(readCompatibilityCatalog(async url => {
      expect(url).toBe('https://raw.githubusercontent.com/korsun009/app-svichka/main/codex-compatibility.json')
      return new Response('catalog')
    })).resolves.toBe('catalog')
  })

  it('selects only a newer stable release for the exact installation kind and architecture', async () => {
    const { discoverRelease } = await import('../../src/main/release-download')
    const version = '3.1.0'
    const signed = envelope(manifest)
    const release = { tag_name: 'v' + version, draft: false, prerelease: false,
      assets: [{ name: artifact.name, size: artifact.size }, { name: 'switcher-updates.json', size: 500 }] }
    const verify = (data: unknown, tag: string) => verifyUpdateManifest(data, tag, trust)
    const respond = (value: object) => async (url: string) => {
      if (url === 'https://api.github.com/repos/korsun009/app-svichka/releases/latest') return Response.json(value)
      expect(url).toBe('https://github.com/korsun009/app-svichka/releases/download/v3.1.0/switcher-updates.json')
      return Response.json(signed)
    }
    await expect(discoverRelease(respond(release), { arch, kind }, '3.0.0', verify)).resolves.toMatchObject({ version, asset: artifact })
    await expect(discoverRelease(respond(release), { arch, kind }, version, verify)).resolves.toBeNull()
    await expect(discoverRelease(respond({ ...release, prerelease: true }), { arch, kind }, '3.0.0', verify)).resolves.toBeNull()
    await expect(discoverRelease(respond({ error: 'upstream' }), { arch, kind }, '3.0.0', verify)).rejects.toThrow('release metadata')
    await expect(discoverRelease(respond({ ...release, tag_name: 'invalid' }), { arch, kind }, '3.0.0', verify)).rejects.toThrow('release version')
    await expect(discoverRelease(respond(release), { arch, kind: 'msi' }, '3.0.0', verify)).rejects.toThrow('No artifact')
    await expect(discoverRelease(respond({ ...release, assets: [{ name: 'switcher-updates.json', size: 500 }] }), { arch, kind }, '3.0.0', verify)).rejects.toThrow()
  })

  it('retains the range across trusted redirects and rejects untrusted hosts before connecting', async () => {
    const { createUpdateRequest } = await import('../../src/main/release-download')
    const calls: string[] = []
    const fetcher: typeof fetch = async (url, request) => {
      calls.push(String(url))
      expect(new Headers(request?.headers).get('range')).toBe('bytes=1-2')
      if (calls.length === 1) return new Response(null, { status: 302, headers: { location: 'https://release-assets.githubusercontent.com/item' } })
      return new Response('ab', { status: 206 })
    }
    await expect(createUpdateRequest(fetcher)('https://github.com/fixture', { range: 'bytes=1-2' })).resolves.toHaveProperty('status', 206)
    expect(calls).toHaveLength(2)
    const hostile: typeof fetch = async () => new Response(null, { status: 302, headers: { location: 'https://example.test/payload' } })
    await expect(createUpdateRequest(hostile)('https://github.com/fixture')).rejects.toThrow('Untrusted update destination')
  })

  it.each(['delta', 'malformed-range', 'broken-data', 'full-hash', 'invalid-base'] as const)('handles %s without using an unverified partial file', async scenario => {
    const { mkdtemp, unlink, readFile, writeFile, readdir, rm } = await import('node:fs/promises')
    const { tmpdir } = await import('node:os')
    const { join } = await import('node:path')
    const { downloadRelease } = await import('../../src/main/release-download')
    const fixture = await mkdtemp(join(tmpdir(), 'switcher-release-'))
    const destination = join(fixture, 'download')
    const old = Buffer.from('aaabbbcccddd')
    const next = Buffer.from('aaaXYZcccbbb')
    const hash = (bytes: Buffer) => createHash('sha256').update(bytes).digest('hex')
    const mapOf = (source: Buffer) => map((source.toString().match(/.{3}/g) ?? []).map(block => createHash('sha256').update(block).digest('base64')))
    const oldMap = mapOf(old)
    const newMap = mapOf(next)
    const fileMap = artifact.name + '.range.blockmap'
    const nextAsset = { ...artifact, sha256: hash(next), size: next.length, blockMap: { name: fileMap, sha256: hash(newMap), size: newMap.length } }
    const candidate = { version: '3.1.0', date: null, envelope: { ...envelope(manifest), schema: 1 as const }, asset: nextAsset }
    const baseline = { installer: join(fixture, 'old'), map: join(fixture, 'old-map'),
      artifact: { ...artifact, sha256: hash(old), size: old.length, blockMap: { name: 'old-map', sha256: hash(oldMap), size: oldMap.length } } }
    let rangeCalls = 0
    let fullCalls = 0
    const request = async (url: string, headers?: HeadersInit) => {
      if (url.endsWith(fileMap)) return new Response(new Uint8Array(newMap))
      const range = new Headers(headers).get('range')
      if (!range) {
        fullCalls++
        return new Response(new Uint8Array(scenario === 'full-hash' && fullCalls === 1 ? Buffer.alloc(next.length) : next))
      }
      rangeCalls++
      if (scenario === 'malformed-range') return new Response('XYZ', { status: 200 })
      const bytes = scenario === 'broken-data' ? 'NOP' : 'XYZ'
      return new Response(bytes, { status: 206, headers: { 'content-range': 'bytes 3-5/12' } })
    }
    try {
      await writeFile(baseline.installer, old)
      await writeFile(baseline.map, oldMap)
      if (scenario === 'invalid-base') await unlink(baseline.installer)
      if (scenario === 'full-hash') {
        await expect(downloadRelease(candidate, destination, null, () => {}, request)).rejects.toThrow('hash mismatch')
        expect(await readdir(destination)).not.toContain(nextAsset.name)
        expect(await readdir(destination)).not.toContain(nextAsset.name + '.partial')
      }
      const result = await downloadRelease(candidate, destination, scenario === 'full-hash' ? null : baseline, () => {}, request)
      expect(await readFile(result.destination)).toEqual(next)
      if (scenario === 'delta') {
        expect(result).toMatchObject({ mode: 'differential', reused: 9 })
        expect(rangeCalls).toBe(1)
        expect(fullCalls).toBe(0)
      } else {
        expect(result.mode).toBe('full')
        expect(fullCalls).toBe(scenario === 'full-hash' ? 2 : 1)
      }
    } finally { await rm(fixture, { recursive: true, force: true }) }
  })
})
