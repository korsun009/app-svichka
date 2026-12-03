import { win32 } from 'node:path'
import type { BackendClient } from './backend-client'
import type { Candidate } from './release-download'
import { compareVersions, validVersion, verifyUpdateManifest } from './update-manifest'
import type { Installation } from './windows-installation'

type Target = Pick<Installation, 'kind' | 'arch' | 'scope' | 'executable'>
const maximumOfferLength = 96 * 1024

function sameInstallation(cached: Partial<Target> | undefined, current: Target): boolean {
  return cached?.kind === current.kind && cached.arch === current.arch && cached.scope === current.scope &&
    typeof cached.executable === 'string' &&
    win32.normalize(cached.executable).toLowerCase() === win32.normalize(current.executable).toLowerCase()
}

export function createReleaseDiscoveryCache(bridge: Pick<BackendClient, 'invoke'>,
  getInstallation: () => Promise<Installation>, currentVersion: string, verify = verifyUpdateManifest) {
  return {
    async loadOffer(): Promise<Candidate | null> {
      const response = await bridge.invoke<string>('getReleaseOffer')
      if (!response.ok) throw new Error('Could not read the last release offer')
      if (typeof response.data !== 'string' || response.data.length > maximumOfferLength) return null
      let saved
      try { saved = JSON.parse(response.data) } catch { return null }
      if (saved?.schema !== 1 || saved.currentVersion !== currentVersion || !validVersion(saved.version) ||
        compareVersions(saved.version, currentVersion) <= 0) return null
      const installation = await getInstallation()
      if (!sameInstallation(saved.target, installation)) return null
      try {
        const manifest = verify(saved.envelope, saved.version)
        const asset = manifest.artifacts.find(item => item.kind === installation.kind && item.arch === installation.arch)
        if (!asset) return null
        const date = typeof saved.date === 'string' && Number.isFinite(Date.parse(saved.date)) ? saved.date : null
        return { version: saved.version, date, asset, envelope: saved.envelope, ...(typeof saved.notes === 'string' ? {notes:saved.notes.slice(0,16000)} : {}) }
      } catch { return null }
    },

    async saveOffer(candidate: Candidate | null): Promise<void> {
      let offer: string | null = null
      if (candidate) {
        const { kind, arch, scope, executable } = await getInstallation()
        const { version, date, asset, envelope } = candidate
        if (asset.kind !== kind || asset.arch !== arch || compareVersions(version, currentVersion) <= 0) return
        offer = JSON.stringify({ schema: 1, currentVersion, target: { kind, arch, scope, executable }, version, date, envelope, notes: candidate.notes })
        if (offer.length > maximumOfferLength) throw new Error('Release offer exceeds storage limit')
      }
      const result = await bridge.invoke('saveReleaseOffer', { offer })
      if (!result.ok) throw new Error('Could not save the last release offer')
    }
  }
}
