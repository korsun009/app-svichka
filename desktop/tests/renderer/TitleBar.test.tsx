import { act, fireEvent, render, screen } from '@testing-library/react'
import { expect, it, vi } from 'vitest'
import { TitleBar } from '../../src/renderer/src/TitleBar'
import { createTranslator } from '../../src/renderer/src/locales/i18n'

it('uses the localized window actions and tracks changes initiated by Windows', async () => {
  const unsubscribe = vi.fn()
  const controls = { minimize: vi.fn(), toggleMaximize: vi.fn(), close: vi.fn(), isMaximized: vi.fn(async () => false),
    onMaximized: vi.fn((_change: (state: boolean) => void) => unsubscribe) }
  window.svichkaWindow = controls
  const { unmount } = render(<TitleBar t={createTranslator('en')} />)
  fireEvent.click(screen.getByRole('button', { name: 'Minimize window' }))
  fireEvent.click(screen.getByRole('button', { name: 'Maximize window' }))
  act(() => controls.onMaximized.mock.calls[0][0](true))
  expect(screen.getByRole('button', { name: 'Restore window size' })).toBeVisible()
  fireEvent.click(screen.getByRole('button', { name: 'Close window' }))
  expect(controls.minimize).toHaveBeenCalledOnce()
  expect(controls.toggleMaximize).toHaveBeenCalledOnce()
  expect(controls.close).toHaveBeenCalledOnce()
  unmount()
  expect(unsubscribe).toHaveBeenCalledOnce()
})
