import { app } from 'electron'
import { createPublicKey } from 'node:crypto'
import { mkdtemp, readFile, writeFile } from 'node:fs/promises'
import { basename, isAbsolute, join } from 'node:path'
import type { BackendClient } from './backend-client'
import { discoverRelease, downloadRelease, readCompatibilityCatalog, resetAnnouncementsUrl } from './release-download'
import { fetchGithubCatalog } from './github-catalog'
import { type UpdateRequest } from './update-differential'
import { verifyUpdateManifest } from './update-manifest'
import { UpdateManager } from './update-manager'
import { copyOwnedFiles, createOwnedUpdateDirectory, removeUpdateDirectory } from './portable-update-files'

// Only the unbundled, isolated Playwright launcher can exercise the local channel.
// A fixture can exercise discovery and download; it never executes its payload.
export function createFixtureReleaseManager(bridge: BackendClient) {
  if (app.isPackaged || process.env.CODEX_SWITCHER_E2E !== '1') throw new Error('Only local E2E can configure a release fixture')
  const root = process.env.CODEX_SWITCHER_CORE_ROOT ?? ''
  const url = new URL(process.env.CODEX_SWITCHER_E2E_UPDATE_URL!)
  if (!isAbsolute(root) || !basename(root).startsWith('profile-core-') ||
    process.env.CODEX_SWITCHER_DATA_DIR !== join(root, 'database') || app.getPath('userData') !== join(root, 'electron') ||
    url.protocol !== 'http:' || url.hostname !== '127.0.0.1' || !url.port || url.pathname !== '/' || url.username || url.password) {
    throw new Error('Invalid isolated release fixture')
  }
  const request: UpdateRequest = (address, headers) => {
    const destination = new URL(new URL(address).pathname, url)
    if (destination.origin !== url.origin) throw new Error('Invalid fixture route')
    return fetch(destination, { headers, redirect: 'error', signal: AbortSignal.timeout(5000) })
  }
  const currentVersion = app.getVersion() === '0.0.0' ? '3.1.0' : app.getVersion()
  let resetEtag: string | undefined
  return new UpdateManager({
    supported: true,
    currentVersion,
    discover: async () => {
      if (await readFile(join(root, 'fixture.marker'), 'utf8') !== 'profile-core-v1') throw new Error('Invalid fixture marker')
      const trust = { id: 'local-test', key: createPublicKey(await readFile(join(root, 'release-test-public.pem'))) }
      return discoverRelease(request, { arch: 'x64', kind: 'portable' }, currentVersion, (data, version) => verifyUpdateManifest(data, version, trust))
    },
    handoff: async candidate => {
      const session = join(root, 'session-' + 'a'.repeat(32))
      await createOwnedUpdateDirectory(session)
      await copyOwnedFiles(join(root, 'fixture-installed'), join(root, 'fixture-helper'))
      await copyOwnedFiles(join(root, 'fixture-helper'), join(session, 'old'))
      await removeUpdateDirectory(root, session)
      const directory = await mkdtemp(join(root, 'release-download-'))
      const download = await downloadRelease(candidate, directory, null, () => undefined, request)
      await writeFile(join(root, 'fixture-release-result.json'), JSON.stringify({ version: candidate.version, ...download }))
      return true
    },
    refreshCatalog: async () => {
      await bridge.invoke('importCodexCompatibility', { catalog: await readCompatibilityCatalog(request) })
      const next = await fetchGithubCatalog(request, resetAnnouncementsUrl, resetEtag)
      if (!next) return
      if (!(await bridge.invoke('importResetAnnouncements', { catalog: next.catalog })).ok) throw new Error('Invalid reset fixture')
      resetEtag = next.etag
    },
    loadDismissal: async () => (await bridge.invoke<string>('getDismissedRelease')).data,
    saveDismissal: async version => {
      if (!(await bridge.invoke('dismissRelease', { version })).ok) throw new Error('Fixture dismissal failed')
    },
    pollIntervalMs: 2_000
  })
}
