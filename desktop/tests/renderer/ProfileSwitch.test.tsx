import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { BackendCommand, ProfileSummary, RuntimeSummary, SwitchStatus } from '../../src/shared/contracts'
import { createTranslator } from '../../src/renderer/src/locales/i18n'
import { NotificationStack, useNotifications } from '../../src/renderer/src/Notifications'
import { useProfileSwitch } from '../../src/renderer/src/useProfileSwitch'

const t = createTranslator('en')
const active: ProfileSummary = { name: 'first', displayName: 'First', active: true, hasCredentials: true, credentialStatus: 'ready' }
const other: ProfileSummary = { ...active, name: 'second', displayName: 'Second', active: false }
const runtime: RuntimeSummary = { state: 'running', version: null, verified: false }
const status = (phase: SwitchStatus['phase'], details: Partial<SwitchStatus> = {}): SwitchStatus => ({
  phase, deadline: null, durationMs: 0, warning: null, message: null, ...details
})
const ok = (data: unknown) => ({ id: 'request', ok: true, error: null, data })

function setup(invoke: ReturnType<typeof vi.fn<(command: BackendCommand, payload: unknown) => Promise<unknown>>>, state = runtime) {
  vi.stubGlobal('codexSwitcher', { invoke })
  const refresh = vi.fn<() => Promise<unknown>>(async () => ({}))
  function Fixture() {
    const { put, items, dismiss } = useNotifications()
    const { activate, active: switching, starting } = useProfileSwitch(t, put, refresh)
    return <>
      <button disabled={starting} onClick={() => void activate(active, state)}>First</button>
      <button disabled={starting} onClick={() => void activate(other, state)}>Second</button>
      <button disabled={starting} onClick={() => void activate(other, state, ['office', 'laptop'])}>Linked</button>
      <button disabled={switching}>Edit profiles</button>
      <NotificationStack items={items} dismiss={dismiss} t={t} />
    </>
  }
  return { ...render(<Fixture />), refresh }
}

async function click(name: string) {
  await act(async () => { fireEvent.click(screen.getByRole('button', { name })) })
}

function notices() {
  return within(screen.getByRole('region', { name: 'Notifications' }))
}

describe('profile switch feedback', () => {
  beforeEach(() => vi.useFakeTimers())
  it('unlocks editing during detached observation and updates only the original result', async () => {
    let phase: SwitchStatus['phase'] = 'observing'
    const invoke = vi.fn(async (command: BackendCommand) =>
      command === 'startProfileSwitch' ? ok({ operationId: 'original' }) : ok(status(phase, {
        chats: [{ id: 'target', title: 'Build', state: phase === 'observing' ? 'unavailable' : 'alreadyStarted' }]
      })))
    setup(invoke)
    await click('First')
    expect(screen.getByRole('button', { name: 'Edit profiles' })).toBeEnabled()
    expect(notices().getByRole('status')).toHaveTextContent('Need verification: 1')
    phase = 'complete'
    await act(async () => vi.advanceTimersByTimeAsync(5000))
    expect(notices().getByRole('status')).toHaveTextContent('Resumed on their own: 1')
    expect(notices().queryByText(/Need verification/)).toBeNull()
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.useRealTimers()
  })

  it('keeps peer acknowledgements separate from the local result and stops after the last result', async () => {
    let remote = 'waiting'
    const invoke = vi.fn(async (command: BackendCommand, _payload: unknown) =>
      ok(command === 'startProfileSwitch' ? { operationId: 'switch' } : command === 'getPeerSwitchStatus'
        ? [{ id: 'office', label: 'Office', outcome: remote }, { id: 'laptop', label: 'Laptop', outcome: 'denied' }]
        : status('complete')))
    setup(invoke)
    await click('Linked')
    expect(invoke).toHaveBeenCalledWith('startProfileSwitch', { name: other.name, peerIds: ['office', 'laptop'] })
    await click('Expand notifications (3)')
    expect(notices().getByRole('alert')).toHaveTextContent('Laptop · ' + t('peers.denied'))
    expect(notices().getByText(t('profiles.switched', { name: 'Second' }))).toBeVisible()
    remote = 'done'
    await act(() => vi.advanceTimersByTimeAsync(1_000))
    expect(notices().getByText('Office · ' + t('peers.done', { name: 'Second' }))).toBeVisible()
    await act(() => vi.advanceTimersByTimeAsync(4_000))
    expect(invoke.mock.calls.filter(([command]) => command === 'getPeerSwitchStatus')).toHaveLength(2)
  })

  it.each([
    { button: 'First', profile: active, state: runtime, key: 'profiles.restarted' },
    { button: 'Second', profile: other, state: runtime, key: 'profiles.switched' },
    { button: 'Second', profile: other, state: { ...runtime, state: 'closed' }, key: 'profiles.opened' }
  ] as const)('reports $key when starting $button with Codex $state.state', async ({ button, profile, state, key }) => {
    const invoke = vi.fn(async (command: BackendCommand, _payload: unknown) =>
      ok(command === 'startProfileSwitch' ? { operationId: 'op' } : status('complete')))
    const { refresh } = setup(invoke, state)
    await click(button)
    expect(invoke.mock.calls).toEqual([
      ['startProfileSwitch', { name: profile.name }],
      ['getSwitchStatus', { operationId: 'op' }]
    ])
    expect(notices().getByRole('status')).toHaveTextContent(t(key, { name: profile.displayName }))
    expect(notices().queryByRole('alert')).toBeNull()
    expect(screen.getByRole('button', { name: button })).toBeEnabled()
    expect(refresh).toHaveBeenCalledOnce()
  })

  it.each(['complete', 'failed'] as const)('reports verified available and restored drafts for %s', async phase => {
    const invoke = vi.fn(async (command: BackendCommand) =>
      ok(command === 'startProfileSwitch' ? { operationId: 'draft' } : status(phase, { availableDrafts: 2, restoredDrafts: 1 })))
    setup(invoke)
    await click('First')
    const summary = notices().getByRole(phase === 'complete' ? 'status' : 'alert')
    expect(summary).toHaveTextContent(t('v4.draftsAvailable', { count: 2 }))
    expect(summary).toHaveTextContent(t('v4.draftsRestored', { count: 1 }))
  })

  it('keeps a successful launch with unavailable capture distinct from a failed launch', async () => {
    const invoke = vi.fn(async (command: BackendCommand, payload: unknown) => {
      if (command === 'startProfileSwitch') return ok({ operationId: (payload as { name: string }).name })
      if ((payload as { operationId: string }).operationId === active.name) {
        return ok(status('complete', { warning: 'captureUnavailable' }))
      }
      return ok(status('failed', { message: 'The window did not open.' }))
    })
    setup(invoke)
    await click('First')
    expect(notices().getByRole('status')).toHaveTextContent(t('profiles.restarted', { name: 'First' }))
    expect(notices().getByRole('status')).toHaveTextContent(t('profiles.captureUnavailable'))

    await click('Second')
    const alert = notices().getByRole('alert')
    expect(alert).toHaveTextContent(t('notifications.failed', { name: 'Second' }))
    expect(alert).toHaveTextContent('The window did not open.')
    expect(notices().queryByRole('status')).toBeNull()
  })

  it('locks new starts until the first launch opens, then reports replacement under its original profile', async () => {
    const phases = new Map<string, SwitchStatus>([
      [active.name, status('starting')],
      [other.name, status('complete')]
    ])
    const invoke = vi.fn(async (command: BackendCommand, payload: unknown) =>
      command === 'startProfileSwitch'
        ? ok({ operationId: (payload as { name: string }).name })
        : ok(phases.get((payload as { operationId: string }).operationId)))
    const { refresh } = setup(invoke)
    await click('First')
    expect(screen.getByRole('button', { name: 'Second' })).toBeDisabled()
    await click('Second')
    expect(invoke.mock.calls.filter(([command]) => command === 'startProfileSwitch')).toHaveLength(1)

    phases.set(active.name, status('waiting', { deadline: Date.now() + 5_000, durationMs: 5_000 }))
    await act(() => vi.advanceTimersByTimeAsync(500))
    expect(notices().getByRole('progressbar')).toHaveAttribute('aria-valuenow', '90')
    expect(screen.getByRole('button', { name: 'Second' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Edit profiles' })).toBeDisabled()

    await click('Second')
    expect(notices().getByRole('status')).toHaveTextContent(t('profiles.switched', { name: 'Second' }))
    expect(screen.getByRole('button', { name: 'Edit profiles' })).toBeDisabled()
    phases.set(active.name, status('replaced'))
    await act(() => vi.advanceTimersByTimeAsync(500))
    await click('Expand notifications (2)')
    expect(notices().getAllByRole('status').map(row => row.textContent)).toEqual([
      t('profiles.switched', { name: 'Second' }),
      t('notifications.replaced', { name: 'First' })
    ])
    expect(notices().queryByRole('progressbar')).toBeNull()
    expect(screen.getByRole('button', { name: 'Edit profiles' })).toBeEnabled()
    expect(refresh).toHaveBeenCalledTimes(2)
  })

  it('slows polling after consecutive transport errors and stops polling when unmounted', async () => {
    const invoke = vi.fn(async (command: BackendCommand, _payload: unknown) => {
      if (command === 'startProfileSwitch') return ok({ operationId: 'op' })
      throw new Error('transport closed')
    })
    const { unmount } = setup(invoke)
    await click('First')
    await act(() => vi.advanceTimersByTimeAsync(1_000))
    expect(notices().getByRole('status')).toHaveTextContent(t('notifications.disconnected', { name: 'First' }))
    expect(screen.getByRole('button', { name: 'Second' })).toBeEnabled()
    expect(invoke).toHaveBeenCalledTimes(4)

    await act(() => vi.advanceTimersByTimeAsync(2_499))
    expect(invoke).toHaveBeenCalledTimes(4)
    await act(() => vi.advanceTimersByTimeAsync(1))
    expect(invoke).toHaveBeenCalledTimes(5)
    unmount()
    await act(() => vi.advanceTimersByTimeAsync(15_000))
    expect(invoke).toHaveBeenCalledTimes(5)
  })

  it('reloads the active profile when the final switch result arrives after a connection loss', async () => {
    let connected = false
    const invoke = vi.fn(async (command: BackendCommand, _payload: unknown) => {
      if (command === 'startProfileSwitch') return ok({ operationId: 'op' })
      if (!connected) throw new Error('transport closed')
      return ok(status('complete'))
    })
    const { refresh } = setup(invoke)
    await click('Second')
    await act(() => vi.advanceTimersByTimeAsync(1_000))
    expect(notices().getByRole('status')).toHaveTextContent(t('notifications.disconnected', { name: 'Second' }))
    expect(refresh).not.toHaveBeenCalled()

    connected = true
    await act(() => vi.advanceTimersByTimeAsync(2_500))
    expect(notices().getByRole('status')).toHaveTextContent(t('profiles.switched', { name: 'Second' }))
    expect(refresh).toHaveBeenCalledOnce()
  })

  it('retries one unavailable profile read when the first status is already complete', async () => {
    const invoke = vi.fn(async (command: BackendCommand, _payload: unknown) =>
      ok(command === 'startProfileSwitch' ? { operationId: 'op' } : status('complete')))
    const { refresh } = setup(invoke)
    refresh.mockResolvedValueOnce(null)
    await click('Second')
    expect(refresh).toHaveBeenCalledTimes(2)
    await act(() => vi.advanceTimersByTimeAsync(3_000))
    expect(refresh).toHaveBeenCalledTimes(2)
  })

  it.each(['before', 'after'] as const)('retries a failed bootstrap that resolves %s the final status', async order => {
    let phase: SwitchStatus['phase'] = 'waiting'
    const invoke = vi.fn(async (command: BackendCommand, _payload: unknown) =>
      ok(command === 'startProfileSwitch' ? { operationId: 'op' } : status(phase)))
    const { refresh } = setup(invoke)
    let failReload!: () => void
    refresh.mockReturnValueOnce(new Promise(resolve => { failReload = () => resolve(null) }))
    await click('Second')
    expect(refresh).toHaveBeenCalledOnce()

    if (order === 'before') await act(async () => failReload())
    phase = 'complete'
    await act(() => vi.advanceTimersByTimeAsync(500))
    if (order === 'after') {
      expect(refresh).toHaveBeenCalledOnce()
      await act(async () => failReload())
    }
    expect(refresh).toHaveBeenCalledTimes(2)
    await act(() => vi.advanceTimersByTimeAsync(3_000))
    expect(refresh).toHaveBeenCalledTimes(2)
  })
})
