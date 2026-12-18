import { afterEach, describe, expect, it, vi } from 'vitest'
import { GithubUnavailable } from '../../src/main/github-catalog'
import { UpdateManager, UpdatePermissionsError } from '../../src/main/update-manager'
import type { Candidate } from '../../src/main/release-download'

function candidate(version = '3.1.1'): Candidate {
  return { version, date: null, asset: { name: 'test', size: 1, kind: 'portable', arch: 'x64', sha256: 'a'.repeat(64) },
    envelope: { schema: 1, payload: '', signature: '', keyId: 'test' } }
}

function setup(supported = true) {
  const discover = vi.fn(async (): Promise<Candidate | null> => candidate())
  const handoff = vi.fn(async (_candidate: Candidate) => true)
  const refreshCatalog = vi.fn(async () => {})
  let dismissed: string | null = null
  const loadDismissal = vi.fn(async () => dismissed)
  const saveDismissal = vi.fn(async (version: string) => { dismissed = version })
  const options = { supported, currentVersion: '3.1.0', discover, handoff, refreshCatalog, loadDismissal, saveDismissal, pollIntervalMs: 1000 }
  return { manager: new UpdateManager(options), options, discover, handoff, refreshCatalog, saveDismissal }
}

afterEach(() => vi.useRealTimers())

describe('release detection and one-click handoff', () => {
  it('distinguishes preparation, folder protection and discovery failures on retry', async () => {
    const { manager, handoff, discover } = setup()
    handoff.mockRejectedValueOnce(new Error('copy failed'))
    expect(await manager.start()).toMatchObject({ phase: 'error', errorStage: 'prepare', availableVersion: '3.1.1' })
    handoff.mockResolvedValueOnce(false)
    expect((await manager.start()).errorStage).toBe('prepare')
    handoff.mockRejectedValueOnce(new UpdatePermissionsError())
    expect((await manager.start()).errorStage).toBe('permissions')
    discover.mockRejectedValueOnce(new Error('offline'))
    expect((await manager.start()).errorStage).toBeUndefined()
    expect((await manager.check()).errorStage).toBeUndefined()
  })

  it('does nothing in unpackaged development', async () => {
    const { manager, discover } = setup(false)
    manager.beginPolling()
    expect((await manager.start()).phase).toBe('disabled')
    expect(discover).not.toHaveBeenCalled()
  })

  it('checks in the background once per interval and never downloads on its own', async () => {
    vi.useFakeTimers()
    const { manager, discover, handoff, refreshCatalog } = setup()
    manager.beginPolling()
    manager.beginPolling()
    await vi.advanceTimersByTimeAsync(2000)
    expect(discover).toHaveBeenCalledTimes(3)
    expect(refreshCatalog).toHaveBeenCalledTimes(3)
    expect(manager.get().announcement).toBe('3.1.1')
    expect(handoff).not.toHaveBeenCalled()
    manager.stopPolling()
    await vi.advanceTimersByTimeAsync(1000)
    expect(discover).toHaveBeenCalledTimes(3)
  })

  it('holds one outage status through retries and rechecks the release on recovery', async () => {
    vi.useFakeTimers()
    const { manager, refreshCatalog, discover } = setup()
    refreshCatalog.mockRejectedValue(new GithubUnavailable())
    manager.beginPolling()
    await vi.advanceTimersByTimeAsync(0)
    expect(manager.get().githubUnavailable).toBe(true)
    await vi.advanceTimersByTimeAsync(1000)
    expect(manager.get().githubUnavailable).toBe(true)
    refreshCatalog.mockResolvedValue(undefined)
    await vi.advanceTimersByTimeAsync(1000)
    expect(manager.get().githubUnavailable).toBe(false)
    expect(discover.mock.calls.length).toBeGreaterThanOrEqual(3)
    manager.stopPolling()
  })

  it('keeps the warning while only the release endpoint is unreachable', async () => {
    vi.useFakeTimers()
    const { manager, discover } = setup()
    discover.mockRejectedValue(new GithubUnavailable())
    manager.beginPolling()
    await vi.advanceTimersByTimeAsync(2000)
    expect(manager.get().githubUnavailable).toBe(true)
    discover.mockResolvedValue(null)
    await manager.check()
    expect(manager.get().githubUnavailable).toBe(false)
    manager.stopPolling()
  })

  it('does not mistake a healthy catalog for repeated release API recoveries', async () => {
    vi.useFakeTimers()
    const { options, discover } = setup()
    const manager = new UpdateManager({ ...options, pollIntervalMs: undefined })
    discover.mockRejectedValue(new GithubUnavailable())
    manager.beginPolling()
    await vi.advanceTimersByTimeAsync(240_000)
    expect(discover).toHaveBeenCalledTimes(1)
    expect(options.refreshCatalog).toHaveBeenCalledTimes(5)
    expect(manager.get().githubUnavailable).toBe(true)
    manager.stopPolling()
  })

  it('does not schedule a stale heartbeat after an interrupted application shutdown', async () => {
    vi.useFakeTimers()
    const { manager, refreshCatalog } = setup()
    let finish!: () => void
    refreshCatalog.mockImplementationOnce(() => new Promise(ok => { finish = ok }))
    manager.beginPolling()
    manager.stopPolling()
    manager.beginPolling()
    await vi.advanceTimersByTimeAsync(0)
    expect(refreshCatalog).toHaveBeenCalledTimes(2)
    finish()
    await vi.advanceTimersByTimeAsync(1000)
    expect(refreshCatalog).toHaveBeenCalledTimes(3)
    manager.stopPolling()
  })
  it('rechecks before handoff, picks a newer release and never hands off twice', async () => {
    const { manager, discover, handoff } = setup()
    await manager.check()
    const latest = candidate('3.1.2')
    discover.mockResolvedValue(latest)
    expect(manager.start()).toBe(manager.start())
    await manager.start()
    expect(handoff).toHaveBeenCalledExactlyOnceWith(latest)
  })

  it('stays open when the candidate has disappeared and distinguishes network failure', async () => {
    const { manager, discover, handoff } = setup()
    await manager.check()
    discover.mockResolvedValueOnce(null).mockRejectedValueOnce(new Error('network'))
    expect((await manager.start()).phase).toBe('up-to-date')
    expect((await manager.check()).phase).toBe('error')
    expect(handoff).not.toHaveBeenCalled()
  })

  it('restores the last signed offer offline but requires fresh discovery before starting', async () => {
    const { options, discover, handoff } = setup()
    const previous = candidate()
    const loadOffer = vi.fn(async () => previous)
    const saveOffer = vi.fn(async (_offer: Candidate | null) => {})
    const manager = new UpdateManager({ ...options, loadOffer, saveOffer })
    discover.mockRejectedValue(new Error('offline'))
    expect(await manager.check()).toMatchObject({ phase: 'error', availableVersion: previous.version, announcement: previous.version })
    expect((await manager.start()).phase).toBe('error')
    expect(handoff).not.toHaveBeenCalled()
    expect(saveOffer).not.toHaveBeenCalled()
    discover.mockResolvedValue(null)
    expect(await manager.check()).toMatchObject({ phase: 'up-to-date', availableVersion: null, announcement: null })
    expect(saveOffer).toHaveBeenCalledExactlyOnceWith(null)
  })

  it('persists a successful authenticated offer for a later process', async () => {
    const { options, discover } = setup()
    let cached: Candidate | null = null
    const loadOffer = vi.fn(async () => cached)
    const saveOffer = vi.fn(async (offer: Candidate | null) => { cached = offer })
    await new UpdateManager({ ...options, loadOffer, saveOffer }).check()
    expect(cached).toEqual(candidate())
    discover.mockRejectedValue(new Error('offline'))
    expect((await new UpdateManager({ ...options, loadOffer, saveOffer }).check()).availableVersion).toBe('3.1.1')
    expect(saveOffer).toHaveBeenCalledTimes(1)
  })

  it('retains a snooze on a failed read and shows the release again once its deadline expires', async () => {
    const { manager, options } = setup()
    await manager.check()
    await manager.dismiss('3.1.1')
    options.loadDismissal.mockRejectedValueOnce(new Error('Bridge unavailable'))
    expect((await manager.check()).announcement).toBeNull()
    options.loadDismissal.mockResolvedValueOnce(null)
    expect((await manager.check()).announcement).toBe('3.1.1')
  })

  it('remembers only the dismissed version across restarts and shows a new release', async () => {
    const { manager, options, discover, saveDismissal } = setup()
    await manager.check()
    await manager.dismiss('3.3.0')
    expect(saveDismissal).not.toHaveBeenCalled()
    expect((await manager.dismiss('3.1.1')).announcement).toBeNull()
    const restarted = new UpdateManager(options)
    expect((await restarted.check()).announcement).toBeNull()
    discover.mockResolvedValue(candidate('3.1.2'))
    expect((await restarted.check()).announcement).toBe('3.1.2')
  })
})
