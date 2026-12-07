import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { Welcome } from '../../src/renderer/src/Welcome'
import { ReleaseNotes } from '../../src/renderer/src/release-controls'
import { createTranslator } from '../../src/renderer/src/locales/i18n'
import { version } from '../../package.json'

const t = createTranslator('ru')

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.unstubAllGlobals()
})

it.each([false, true])('shows the appropriate onboarding once per version (upgrade=%s)', (upgrade) => {
  vi.stubGlobal('codexSwitcher', {welcomeEnabled:true})
  const screenView = render(<Welcome ready={false} upgrade={upgrade} t={t} />)
  expect(screen.queryByRole('dialog')).toBeNull()
  screenView.rerender(<Welcome ready upgrade={upgrade} t={t} />)
  expect(screen.getByRole('heading', {name:t(upgrade ? 'v4.changes' : 'v4.welcome',{version})})).toBeVisible()
  fireEvent.click(screen.getByRole('button',{name:t('v4.open')}))
  expect(screen.queryByRole('dialog')).toBeNull()
  screenView.unmount()
  render(<Welcome ready upgrade={upgrade} t={t} />)
  expect(screen.queryByRole('dialog')).toBeNull()
})

it('preserves release formatting as inert text', () => {
  const close=vi.fn()
  const notes='Line one\n<img src=x onerror=alert(1)>'
  render(<ReleaseNotes notes={notes} close={close} t={t}/>)
  expect(screen.getByRole('dialog').textContent).toContain(notes)
  expect(screen.queryByRole('img')).toBeNull()
  fireEvent.click(screen.getByRole('button',{name:t('v4.close')}))
  expect(close).toHaveBeenCalledOnce()
})

it('recognizes an upgrade for a returning desktop with zero profiles', () => {
  vi.stubGlobal('codexSwitcher', { welcomeEnabled: true, welcomeUpgrade: true })
  render(<Welcome ready upgrade={false} t={t} />)
  expect(screen.getByRole('heading', { name: t('v4.changes', { version }) })).toBeVisible()
})

it('preserves first-launch onboarding when the user closes the app before dismissing it', () => {
  vi.stubGlobal('codexSwitcher', { welcomeEnabled: true })
  const view = render(<Welcome ready upgrade={false} t={t} />)
  view.unmount()
  vi.stubGlobal('codexSwitcher', { welcomeEnabled: true, welcomeUpgrade: true })
  render(<Welcome ready upgrade={false} t={t} />)
  expect(screen.getByRole('heading', { name: t('v4.welcome', { version }) })).toBeVisible()
})
