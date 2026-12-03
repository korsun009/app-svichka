import { compareVersions, validVersion } from './update-manifest'
import type { Candidate } from './release-download'
import type { UpdateState } from '../shared/contracts'

interface UpdateManagerOptions {
  currentVersion: string
  supported: boolean
  discover: () => Promise<Candidate | null>
  handoff: (candidate: Candidate) => Promise<boolean>
  refreshCatalog: () => Promise<unknown>
  loadOffer?: () => Promise<Candidate | null>
  saveOffer?: (candidate: Candidate | null) => Promise<unknown>
  stopNetwork?: () => void
  loadDismissal: () => Promise<string | null>
  saveDismissal: (version: string) => Promise<unknown>
  pollIntervalMs?: number
}

export class UpdateManager {
  private state: UpdateState
  private listeners = new Set<() => void>()
  private checking: Promise<UpdateState> | null = null
  private handoff: Promise<UpdateState> | null = null
  private timer: ReturnType<typeof setTimeout> | undefined
  private pollGeneration: symbol | null = null
  private dismissed: string | null = null
  private offerRestored = false

  constructor(private options: UpdateManagerOptions) {
    this.state = { supported: options.supported, currentVersion: options.currentVersion, availableVersion: null,
      releaseDate: null, downloadPercent: null, announcement: null, phase: options.supported ? 'idle' : 'disabled' }
  }

  get(): UpdateState { return { ...this.state } }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener)
    return () => this.listeners.delete(listener)
  }

  private publish(patch: Partial<UpdateState>) {
    this.state = { ...this.state, ...patch }
    for (const listener of this.listeners) listener()
  }

  private showCandidate(candidate: Candidate | null) {
    if (!candidate) {
      this.publish({ phase: 'up-to-date', notes: undefined, availableVersion: null, releaseDate: null, announcement: null })
      return
    }
    const version = candidate.version
    this.publish({ phase: 'available', notes: candidate.notes, availableVersion: version, releaseDate: candidate.date,
      announcement: !this.dismissed || compareVersions(version, this.dismissed) > 0 ? version : null })
  }

  private async acceptDismissal() {
    const dismissed = await this.options.loadDismissal().catch(() => this.dismissed)
    if (dismissed === null) this.dismissed = null
    if (validVersion(dismissed) && (!this.dismissed || compareVersions(dismissed, this.dismissed) > 0)) this.dismissed = dismissed
  }

  private async restoreOffer() {
    if (this.offerRestored || !this.options.loadOffer) return
    try {
      const cached = await this.options.loadOffer()
      this.offerRestored = true
      if (cached) this.showCandidate(cached)
    } catch {
      // A temporarily unavailable store can be retried on the next poll.
    }
  }

  private async refreshOffer() {
    const candidate = await this.options.discover()
    this.offerRestored = true
    this.showCandidate(candidate)
    await this.options.saveOffer?.(candidate).catch(() => undefined)
    return candidate
  }

  check(): Promise<UpdateState> {
    if (this.handoff) return this.handoff
    return this.checkRelease(true)
  }

  private checkRelease(interactive: boolean): Promise<UpdateState> {
    if (!this.options.supported) return Promise.resolve(this.get())
    if (this.checking) return this.checking
    this.checking = (async () => {
      if (interactive) this.publish({ phase: 'checking' })
      try {
        await this.acceptDismissal()
        await this.restoreOffer()
        await this.refreshOffer()
      } catch {
        // The last authenticated offer survives a transient background error.
        if (interactive || !this.state.availableVersion) this.publish({ phase: 'error' })
      }
      return this.get()
    })().finally(() => { this.checking = null })
    return this.checking
  }

  start(): Promise<UpdateState> {
    if (!this.options.supported) return Promise.resolve(this.get())
    if (this.handoff) return this.handoff
    this.handoff = (async () => {
      await this.checking
      this.publish({ phase: 'checking' })
      try {
        const candidate = await this.refreshOffer()
        if (!candidate) return this.get()
        this.publish({ phase: 'handing-off' })
        if (!await this.options.handoff(candidate)) this.publish({ phase: 'error' })
      } catch {
        this.publish({ phase: 'error' })
      }
      return this.get()
    })().finally(() => { this.handoff = null })
    return this.handoff
  }

  async dismiss(version: unknown): Promise<UpdateState> {
    if (validVersion(version) && this.state.announcement === version) {
      await this.options.saveDismissal(version)
      if (!this.dismissed || compareVersions(version, this.dismissed) > 0) this.dismissed = version
      if (this.state.announcement === version) this.publish({ announcement: null })
    }
    return this.get()
  }

  beginPolling(): void {
    if (this.pollGeneration || !this.options.supported) return
    const generation = Symbol()
    this.pollGeneration = generation
    const poll = async () => {
      await Promise.allSettled([this.options.refreshCatalog(), this.handoff ?? this.checkRelease(false)])
      if (this.pollGeneration === generation) this.timer = setTimeout(() => void poll(), this.options.pollIntervalMs ?? 30 * 60_000)
    }
    void poll()
  }

  stopPolling(): void {
    this.pollGeneration = null
    clearTimeout(this.timer)
    this.options.stopNetwork?.()
  }
}
