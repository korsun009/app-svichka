import { open, rm, unlink, mkdir, rename } from 'node:fs/promises'
import { join } from 'node:path'
import { compareVersions, MANIFEST_NAME, validVersion, verifyUpdateManifest, type Asset, type InstallationTarget, type UpdateAsset, type SignedManifest } from './update-manifest'
import { readBlockMap, readBounded, reconstruct, verifyFile, type Baseline, type TransferProgress, type UpdateRequest } from './update-differential'

const repository = 'korsun009/app-svichka'
const repositoryPage = `https://github.com/${repository}`
export const releasePage = `${repositoryPage}/releases`
export const compatibilityIssuesUrl = `${repositoryPage}/issues`
export const compatibilityUrl = `https://raw.githubusercontent.com/${repository}/main/codex-compatibility.json`
export const resetAnnouncementsUrl = `https://raw.githubusercontent.com/${repository}/main/codex-reset-announcements.json`
const latestUrl = `https://api.github.com/repos/${repository}/releases/latest`
const trustedHosts = new Set(['github.com', 'api.github.com', 'raw.githubusercontent.com', 'release-assets.githubusercontent.com', 'objects.githubusercontent.com'])

export interface Candidate {
  notes?: string
  version: string
  date: string | null
  asset: UpdateAsset
  envelope: SignedManifest
}

export function githubAsset(version: string, name: string): string {
  if (!validVersion(version) || !/^[a-zA-Z0-9._-]+$/.test(name)) throw new Error('Invalid release asset path')
  return `${releasePage}/download/v${version}/${name}`
}

export function createUpdateRequest(fetcher: typeof fetch = fetch, timeoutMs = 45_000): UpdateRequest {
  return async (url, headers) => {
    const signal = AbortSignal.timeout(new Headers(headers).has('range') ? Math.min(timeoutMs, 60_000) : timeoutMs)
    let target = new URL(url)
    for (let redirects = 0; redirects <= 5; redirects++) {
      if (target.protocol !== 'https:' || !trustedHosts.has(target.hostname) || target.port || target.username || target.password) {
        throw new Error('Untrusted update destination')
      }
      const response = await fetcher(target, {
        headers: { 'user-agent': 'Svichka', ...Object.fromEntries(new Headers(headers)) },
        redirect: 'manual', signal
      })
      if (![301, 302, 303, 307, 308].includes(response.status)) return response
      await response.body?.cancel().catch(() => undefined)
      const location = response.headers.get('location')
      if (!location) throw new Error('Missing update redirect')
      target = new URL(location, target)
    }
    throw new Error('Too many update redirects')
  }
}

async function readUpdateText(request: UpdateRequest, url: string, limit: number): Promise<string> {
  const response = await request(url)
  if (response.status !== 200) {
    await response.body?.cancel().catch(() => undefined)
    throw new Error(`Update metadata returned ${response.status}`)
  }
  return new TextDecoder('utf-8', { fatal: true }).decode(await readBounded(response, limit))
}

export const readResetCatalog = (request: UpdateRequest) => readUpdateText(request, resetAnnouncementsUrl, 65_536)
export const readCompatibilityCatalog = (request: UpdateRequest) => readUpdateText(request, compatibilityUrl, 65_536)

export async function discoverRelease(request: UpdateRequest, target: InstallationTarget, current: string,
  verify = verifyUpdateManifest): Promise<Candidate | null> {
  const release = JSON.parse(await readUpdateText(request, latestUrl, 1024 ** 2))
  const version: unknown = typeof release?.tag_name === 'string' && release.tag_name.startsWith('v') ? release.tag_name.slice(1) : null
  if (typeof release?.draft !== 'boolean' || typeof release.prerelease !== 'boolean') throw new Error('Invalid release metadata')
  if (release.draft || release.prerelease) return null
  if (!validVersion(version)) throw new Error('Invalid release version')
  if (compareVersions(version, current) <= 0) return null
  if (!Array.isArray(release.assets)) throw new Error('Missing release assets')
  const names = new Map(release.assets.map((asset: { name: string; size: number }) => [asset.name, asset.size]))
  if (!names.has(MANIFEST_NAME)) throw new Error('A newer release has no signed update manifest')
  const envelope = JSON.parse(await readUpdateText(request, githubAsset(version, MANIFEST_NAME), 96 * 1024))
  const manifest = verify(envelope, version)
  const asset = manifest.artifacts.find(item => item.kind === target.kind && item.arch === target.arch)
  if (!asset || names.get(asset.name) !== asset.size) throw new Error('No artifact for this installation')
  const date = typeof release.published_at === 'string' && Number.isFinite(Date.parse(release.published_at)) ? release.published_at : null
  return { version, date, asset, envelope, ...(typeof release.body === 'string' ? { notes: release.body.slice(0, 16000) } : {}) }
}

async function streamAsset(request: UpdateRequest, url: string, asset: Asset, path: string,
  progress: (size: number) => void, network: (size: number) => void): Promise<void> {
  const response = await request(url, { 'accept-encoding': 'identity' })
  const declared = response.headers.get('content-length')
  const encoding = response.headers.get('content-encoding')
  if (response.status !== 200 || (declared !== null && declared !== String(asset.size)) ||
    (encoding !== null && encoding !== 'identity') || !response.body) {
    await response.body?.cancel().catch(() => undefined)
    throw new Error('Invalid complete update response')
  }
  const reader = response.body.getReader()
  let output: Awaited<ReturnType<typeof open>> | undefined
  let size = 0
  try {
    output = await open(path, 'wx')
    for (;;) {
      const { value, done } = await reader.read()
      if (done) break
      network(value.length)
      size += value.length
      if (size > asset.size) throw new Error('Oversized update file')
      let offset = 0
      while (offset < value.length) {
        const { bytesWritten } = await output.write(value, offset, value.length - offset)
        if (!bytesWritten) throw new Error('Update write stalled')
        offset += bytesWritten
      }
      progress(size)
    }
    await output.sync()
  } finally {
    await reader.cancel().catch(() => undefined)
    await output?.close()
  }
  await verifyFile(path, asset)
}

export async function downloadRelease(candidate: Candidate, directory: string, baseline: Baseline | null,
  progress: (step: TransferProgress) => void, request = createUpdateRequest(fetch, 900_000)) {
  const { asset, version } = candidate
  const url = githubAsset(version, asset.name)
  const destination = join(directory, asset.name)
  const temporary = destination + '.partial'
  const map = asset.blockMap ? join(directory, asset.blockMap.name) : null
  let validMap: string | null = null
  let network = 0
  let mode: TransferProgress['mode'] = 'full'
  let reused = 0
  const countNetwork = (size: number) => { network += size }
  await mkdir(directory, { recursive: true })
  try {
    if (map && asset.blockMap) {
      try {
        await streamAsset(request, githubAsset(version, asset.blockMap.name), asset.blockMap, map, () => undefined, countNetwork)
        await readBlockMap(map, asset.blockMap, asset.size)
        validMap = map
      } catch { await unlink(map).catch(() => undefined) }
    }
    if (baseline && validMap) {
      try {
        await reconstruct(request, url, baseline, asset, validMap, temporary, step => {
          reused = step.reused
          progress({ ...step, network })
        }, countNetwork)
        mode = 'differential'
      } catch {
        reused = 0
        await rm(temporary, { force: true })
      }
    }
    if (mode === 'full') {
      const report = (written: number) => progress({ mode, written, network, reused: 0, total: asset.size })
      report(0)
      await streamAsset(request, url, asset, temporary, report, countNetwork)
    }
    await rename(temporary, destination)
    return { destination, map: validMap, network, mode, reused }
  } finally { await rm(temporary, { force: true }) }
}
