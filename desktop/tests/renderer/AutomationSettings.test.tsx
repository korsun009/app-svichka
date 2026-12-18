import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import type { ProfileSummary } from '../../src/shared/contracts'
import { AutomationSettings } from '../../src/renderer/src/AutomationSettings'
import { createTranslator } from '../../src/renderer/src/locales/i18n'
import type { Actions } from '../../src/renderer/src/ui'

const profiles: ProfileSummary[] = ['A', 'B', 'C'].map(name => ({
  name, displayName: name, active: name === 'A', credentialStatus: 'ready', hasCredentials: true
}))
const initial = { enabled: false, fiveHour: 0, weekly: 0, monthly: null,
  order: ['A', 'B'], returnOnReset: false, greetOnReset: false }

function setup(load = vi.fn().mockResolvedValue({ ok: true, data: initial })) {
  const run = vi.fn().mockImplementation(async (_, data) => ({ data }))
  vi.stubGlobal('codexSwitcher', { invoke: load })
  render(<AutomationSettings profiles={profiles} t={createTranslator('ru')} actions={{
    run, busy: false, error: null, fail: vi.fn(), notify: vi.fn(), reset: vi.fn()
  } satisfies Actions} />)
  return run
}

afterEach(() => vi.unstubAllGlobals())

it('keeps greeting independent of switching and persists selected windows and account order', async () => {
  const run = setup()
  const toggle = await screen.findByRole('switch', { name: 'Переключать профили' })
  const save = screen.getByRole('button', { name: 'Сохранить' })
  expect(save).toBeDisabled()
  fireEvent.click(screen.getByRole('switch', { name: /Привет/ }))
  expect(toggle).not.toBeChecked()
  fireEvent.click(toggle)
  fireEvent.click(screen.getByRole('button', { name: 'Выше — B' }))
  fireEvent.click(screen.getByRole('checkbox', { name: 'Включить C' }))
  const weekly = screen.getByRole('spinbutton', { name: 'Неделя' })
  fireEvent.change(weekly, { target: { value: '100' } })
  expect(save).toBeDisabled()
  fireEvent.change(weekly, { target: { value: '20' } })
  fireEvent.click(save)
  expect(run).toHaveBeenCalledWith('setAutomation', {
    ...initial, enabled: true, weekly: 20, order: ['B', 'A', 'C'], greetOnReset: true
  }, expect.any(String))
  await waitFor(() => expect(save).toBeDisabled())
})

it('requires a valid source and destination and at least one monitored window', async () => {
  setup()
  fireEvent.click(await screen.findByRole('switch', { name: 'Переключать профили' }))
  const save = screen.getByRole('button', { name: 'Сохранить' })
  fireEvent.click(screen.getByRole('checkbox', { name: 'Включить B' }))
  expect(save).toBeDisabled()
  fireEvent.click(screen.getByRole('checkbox', { name: 'Включить C' }))
  expect(save).toBeEnabled()
  for (const name of ['Неделя', '5 часов'])
    fireEvent.change(screen.getByRole('spinbutton', { name }), { target: { value: '' } })
  expect(save).toBeDisabled()
})

it('does not replace saved rules with defaults after a read failure', async () => {
  setup(vi.fn().mockRejectedValue(new Error('offline')))
  expect(await screen.findByRole('alert')).toBeVisible()
  expect(screen.queryByRole('button', { name: 'Сохранить' })).toBeNull()
})
