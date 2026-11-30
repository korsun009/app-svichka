import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { NotificationStack, useNotifications } from '../../src/renderer/src/Notifications'
import { createTranslator } from '../../src/renderer/src/locales/i18n'

const t = createTranslator('en')

function Fixture() {
  const { items, put, dismiss } = useNotifications()
  return <>
    <button onClick={() => put('first', { message: 'First saved', tone: 'success' })}>First</button>
    <button onClick={() => put('second', { message: 'Second saved', tone: 'success' })}>Second</button>
    <button onClick={() => put('switch', { message: 'Switching', tone: 'working', pinned: true })}>Start</button>
    <button onClick={() => put('switch', { message: 'Finished', tone: 'success' })}>Finish</button>
    <NotificationStack items={items} dismiss={dismiss} t={t} />
  </>
}

afterEach(() => vi.useRealTimers())

it('keeps each finished notification for its own 20 seconds and retains active work', () => {
  vi.useFakeTimers()
  render(<Fixture />)
  fireEvent.click(screen.getByText('Start'))
  fireEvent.click(screen.getByText('First'))
  act(() => vi.advanceTimersByTime(10_000))
  fireEvent.click(screen.getByText('Second'))
  const toggle = screen.getByRole('button', { name: /Expand notifications/ })
  fireEvent.click(toggle)
  const stack = screen.getByRole('region', { name: 'Notifications' })
  expect(within(stack).getAllByRole('status').map(x => x.textContent)).toEqual(['Second saved', 'First saved', 'Switching'])
  act(() => vi.advanceTimersByTime(10_000))
  expect(screen.queryByText('First saved')).toBeNull()
  act(() => vi.advanceTimersByTime(10_000))
  expect(screen.queryByText('Second saved')).toBeNull()
  expect(screen.getByText('Switching')).toBeVisible()
  expect(screen.queryByRole('button', { name: 'Close notification' })).toBeNull()
  fireEvent.click(screen.getByText('Finish'))
  act(() => vi.advanceTimersByTime(19_999))
  expect(screen.getByText('Finished')).toBeVisible()
  act(() => vi.advanceTimersByTime(1))
  expect(screen.queryByRole('region', { name: 'Notifications' })).toBeNull()
})

