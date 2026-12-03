import { generateKeyPairSync, sign } from 'node:crypto'
import { describe, expect, it, vi } from 'vitest'
import { createReleaseDiscoveryCache } from '../../src/main/release-discovery-cache'
import type { BackendClient } from '../../src/main/backend-client'
import type { Candidate } from '../../src/main/release-download'
import { PRODUCT_ID, assetName, verifyUpdateManifest } from '../../src/main/update-manifest'
import type { Installation } from '../../src/main/windows-installation'

function setup() {
  const target: Installation = { kind: 'nsis', arch: 'x64', scope: 'user',
    directory: 'C:/Test/Switcher', executable: 'C:/Test/Switcher/Svichka.exe' }
  const version = '3.1.1'
  const asset = { name: assetName(version, target), kind: target.kind, arch: target.arch, size: 100, sha256: 'a'.repeat(64) }
  const { privateKey, publicKey } = generateKeyPairSync('ed25519')
  const payload = Buffer.from(JSON.stringify({ schema: 1, product: PRODUCT_ID, version, artifacts: [asset] }))
  const candidate: Candidate = { version, date: '2026-11-30T10:03:00Z', notes: 'Первая строка.\nSecond line.', asset,
    envelope: { schema: 1, keyId: 'test', payload: payload.toString('base64'), signature: sign(null, payload, privateKey).toString('base64') } }
  const verify: typeof verifyUpdateManifest = (value, version) => verifyUpdateManifest(value, version, { id: 'test', key: publicKey })
  let saved: string | null = null
  const invoke = vi.fn(async (command: string, payload?: { offer: string | null }) => {
    if (command === 'saveReleaseOffer') saved = payload!.offer
    return { ok: true, data: command === 'getReleaseOffer' ? saved : true, error: null, id: 'fixture' }
  }) as unknown as BackendClient['invoke']
  const cache = (installation = target, current = '3.1.0') =>
    createReleaseDiscoveryCache({ invoke }, async () => installation, current, verify)
  return { target, candidate, cache, overwrite: (value: string | null) => { saved = value } }
}

describe('signed release offer SQLite client', () => {
  it('restores only a verified offer for the same installation and current version', async () => {
    const { cache, target, candidate } = setup()
    await cache().saveOffer(candidate)
    expect(await cache().loadOffer()).toEqual(candidate)
    expect(await cache({ ...target, scope: 'machine' }).loadOffer()).toBeNull()
    expect(await cache({ ...target, arch: 'ia32' }).loadOffer()).toBeNull()
    expect(await cache({ ...target, kind: 'msi' }).loadOffer()).toBeNull()
    expect(await cache({ ...target, executable: 'X:/Different/Path.exe' }).loadOffer()).toBeNull()
    expect(await cache(target, '3.1.1').loadOffer()).toBeNull()
    await cache().saveOffer(null)
    expect(await cache().loadOffer()).toBeNull()
  })

  it('rejects a corrupted or untrusted envelope, regardless of stored asset data', async () => {
    const { cache, target, candidate, overwrite } = setup()
    overwrite(JSON.stringify({
      schema: 1, currentVersion: '3.1.0',
      target: { kind: target.kind, arch: target.arch, scope: target.scope, executable: target.executable },
      version: candidate.version, date: candidate.date,
      envelope: { ...candidate.envelope, signature: 'A'.repeat(86) + '==' }
    }))
    expect(await cache().loadOffer()).toBeNull()
    overwrite('Malformed file')
    expect(await cache().loadOffer()).toBeNull()
  })
})
