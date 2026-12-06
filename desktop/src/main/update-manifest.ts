import { createPublicKey, verify, type KeyObject } from 'node:crypto'

export const PRODUCT_ID = 'app.codexaccountswitcher.desktop'
export const MANIFEST_NAME = 'switcher-updates.json'
export const MAX_ASSET = 2 * 1024 ** 3
export const MAX_MAP = 2 * 1024 ** 2
export const TRUST = {
  id: 'switcher-2026-01',
  key: createPublicKey({
    key: Buffer.from('MCowBQYDK2VwAyEAWUhzfapbaushFQMJAWWnOVd2rK9/XIxfbAyxwY3LVhI=', 'base64'),
    type: 'spki',
    format: 'der'
  })
}

export type InstallationKind = 'nsis' | 'msi' | 'portable'
export type InstallationArch = 'x64' | 'ia32'
export interface InstallationTarget { kind: InstallationKind; arch: InstallationArch }
export interface Asset { name: string; size: number; sha256: string }
export interface UpdateAsset extends Asset, InstallationTarget {
  blockMap?: Asset
  allowNotSigned?: true
  uninstallerHashes?: string[]
}
export interface UpdateManifest { schema: 1 | 2; product: typeof PRODUCT_ID; version: string; artifacts: UpdateAsset[] }
export interface SignedManifest { schema: 1; keyId: string; payload: string; signature: string }

export const validVersion = (value: unknown): value is string =>
  typeof value === 'string' && /^(0|[1-9]\d{0,7})\.(0|[1-9]\d{0,7})\.(0|[1-9]\d{0,7})$/.test(value)

export function compareVersions(a: string, b: string): number {
  if (!validVersion(a) || !validVersion(b)) throw new Error('Invalid Switcher version')
  const left = a.split('.').map(Number)
  const right = b.split('.').map(Number)
  return left[0] - right[0] || left[1] - right[1] || left[2] - right[2]
}

export function assetName(version: string, { kind, arch }: InstallationTarget): string {
  const suffix = kind === 'portable' ? 'Portable.zip' : kind === 'msi' ? 'Setup.msi' : 'Setup.exe'
  const prefix = compareVersions(version, '3.1.2') < 0 ? 'Codex-Account-Switcher' : 'Svichka'
  return `${prefix}-${version}-${arch}-${suffix}`
}

function object(value: unknown): Record<string, unknown> {
  if (!value || typeof value !== 'object' || Array.isArray(value)) throw new Error('Invalid update metadata')
  return value as Record<string, unknown>
}

function readAsset(value: unknown, name: string, max: number): Asset {
  const input = object(value)
  if (input.name !== name || typeof input.size !== 'number' || !Number.isSafeInteger(input.size) ||
    input.size <= 0 || input.size > max || typeof input.sha256 !== 'string' || !/^[a-f0-9]{64}$/.test(input.sha256)) {
    throw new Error('Invalid update asset')
  }
  return { name, size: input.size, sha256: input.sha256 }
}

export function verifyUpdateManifest(value: unknown, version: string, trust: { id: string; key: KeyObject } = TRUST): UpdateManifest {
  const envelope = object(value)
  if (!validVersion(version) || envelope.schema !== 1 || envelope.keyId !== trust.id ||
    typeof envelope.payload !== 'string' || envelope.payload.length > 65_536 || typeof envelope.signature !== 'string' ||
    !/^[A-Za-z0-9+/]{86}==$/.test(envelope.signature)) throw new Error('Invalid signed update metadata')
  const payload = Buffer.from(envelope.payload, 'base64')
  if (payload.toString('base64') !== envelope.payload ||
    !verify(null, payload, trust.key, Buffer.from(envelope.signature, 'base64'))) throw new Error('Untrusted update metadata')
  const manifest = object(JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(payload)))
  if ((manifest.schema !== 1 && manifest.schema !== 2) || manifest.product !== PRODUCT_ID || manifest.version !== version ||
    !Array.isArray(manifest.artifacts) || !manifest.artifacts.length || manifest.artifacts.length > 6) {
    throw new Error('Wrong update product, version or asset count')
  }
  const seen = new Set<string>()
  const artifacts = manifest.artifacts.map((value: unknown): UpdateAsset => {
    const raw = object(value)
    const { kind, arch } = raw
    if ((kind !== 'nsis' && kind !== 'msi' && kind !== 'portable') || (arch !== 'x64' && arch !== 'ia32')) {
      throw new Error('Unknown update type')
    }
    const name = assetName(version, { kind, arch })
    if (seen.has(name)) throw new Error('Duplicate update type')
    seen.add(name)
    const artifact: UpdateAsset = { ...readAsset(raw, name, MAX_ASSET), kind, arch }
    if (manifest.schema === 2) {
      artifact.allowNotSigned = true
      if (kind === 'nsis') {
        const hashes = raw.uninstallerHashes
        if (!Array.isArray(hashes) || !hashes.length || hashes.length > 2 ||
          hashes.some(hash => typeof hash !== 'string' || !/^[a-f0-9]{64}$/.test(hash))) throw new Error('Invalid uninstaller digests')
        artifact.uninstallerHashes = [...new Set<string>(hashes)]
      }
    }
    return raw.blockMap === undefined ? artifact : { ...artifact, blockMap: readAsset(raw.blockMap, name + '.range.blockmap', MAX_MAP) }
  })
  return { schema: manifest.schema, product: PRODUCT_ID, version, artifacts }
}
