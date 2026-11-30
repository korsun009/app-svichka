import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { expect, it, vi } from 'vitest'
import App from '../../src/renderer/src/App'
import type { BackendCommand, BootstrapData, BridgeResponse, DesktopApi, UpdateState } from '../../src/shared/contracts'

it('confirms renderer readiness only after a working Bootstrap and never on an error screen', async () => {
  const confirmed = vi.fn(async () => {})
  const ready: BootstrapData = {
    profiles: [], limits: [],
    diagnostics: { backendVersion: '3.1.0', codexHome: 'X:\\fixture\\.codex', codexShells: 0,
      codexAppServers: 0, remoteApiConfigured: false, warnings: [] },
    settings: { language: 'ru', theme: 'dark' }
  }
  const update: UpdateState = {
    supported: false, phase: 'disabled', currentVersion: '3.1.0', availableVersion: null,
    releaseDate: null, downloadPercent: null, announcement: null
  }
  const invoke = vi.fn(async (command: BackendCommand): Promise<BridgeResponse> => command === 'bootstrap'
    ? { id: 'fixture', ok: true, error: null, data: ready }
    : { id: 'fixture', ok: true, error: null, data: [] })
  invoke.mockResolvedValueOnce({ id: 'fixture', ok: false, error: 'Synthetic startup error', data: null })
  window.codexSwitcher = {
    invoke: invoke as DesktopApi['invoke'], confirmStartup: confirmed,
    exportProfiles: async () => ({ canceled: true }), importProfiles: async () => ({ canceled: true }),
    openCompatibilityIssues: async () => {}, saveLogs: async () => ({ canceled: true }),
    selectCodexHome: async () => null, updates: {
      get: async () => update, start: async () => update, check: async () => update, dismiss: async () => update
    }
  }
  render(<App />)
  expect(await screen.findByText('Synthetic startup error')).toBeVisible()
  expect(confirmed).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: 'Повторить', exact: true }))
  await screen.findByText('Профилей пока нет')
  await waitFor(() => expect(confirmed).toHaveBeenCalledOnce())
})
