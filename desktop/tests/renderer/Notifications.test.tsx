import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { NotificationStack, useNotifications } from '../../src/renderer/src/Notifications'
import { createTranslator } from '../../src/renderer/src/locales/i18n'

const t = createTranslator('en')

function Fixture({ seconds = 20 }: { seconds?: number }) {
  const { items, put, dismiss } = useNotifications(seconds)
  return <>
    <button onClick={() => put('first', { message: 'First saved', tone: 'success' })}>First</button>
    <button onClick={() => put('second', { message: 'Second saved', tone: 'success' })}>Second</button>
    <button onClick={() => put('switch', { message: 'Switching', tone: 'working', pinned: true })}>Start</button>
    <button onClick={() => put('switch', {
      message: 'Waiting for recovery',
      tone: 'working',
      pinned: true,
      countdown: { deadline: Date.now() + 4_000, durationMs: 4_000 }
    })}>Wait</button>
    <button onClick={() => put('switch', { message: 'Finished', tone: 'success' })}>Finish</button>
    <button onClick={() => put('switch', { message: 'Check the chat', tone: 'warning',
      chats: [{ id: 'ch1', title: 'Build', state: 'pending' }] })}>Result</button>
    <NotificationStack items={items} dismiss={dismiss} t={t} />
  </>
}

afterEach(() => vi.useRealTimers())

it('explains why a single chat needs verification on demand', () => {
  render(<Fixture />)
  fireEvent.click(screen.getByText('Result'))
  fireEvent.click(screen.getByRole('button', { name: 'Chat results' }))
  expect(screen.getByText('Build')).toBeVisible()
  expect(screen.getByText(/Codex has not confirmed the turn state/)).toBeVisible()
})

it('expires identical updates against their original deadline at the chosen duration', () => {
  vi.useFakeTimers()
  render(<Fixture seconds={5} />)
  fireEvent.click(screen.getByText('First'))
  act(() => vi.advanceTimersByTime(3_000))
  fireEvent.click(screen.getByText('First'))
  fireEvent.click(screen.getByText('Second'))
  fireEvent.click(screen.getByRole('button', { name: /Expand notifications/ }))
  act(() => vi.advanceTimersByTime(2_000))
  expect(screen.queryByText('First saved')).toBeNull()
  expect(screen.getByText('Second saved')).toBeVisible()
  act(() => vi.advanceTimersByTime(3_000))
  expect(screen.queryByText('Second saved')).toBeNull()
})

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

it('announces the countdown against its deadline and removes the timer on completion', () => {
  vi.useFakeTimers()
  render(<Fixture />)
  fireEvent.click(screen.getByRole('button', { name: 'Wait' }))

  const countdown = screen.getByRole('progressbar', { name: 'Time until messages are sent' })
  expect(countdown).toHaveAttribute('aria-valuetext', 'Sending in 4 s')
  expect(countdown).toHaveAttribute('aria-valuenow', '100')
  act(() => vi.advanceTimersByTime(2_200))
  expect(countdown).toHaveAttribute('aria-valuetext', 'Sending in 2 s')
  expect(countdown).toHaveAttribute('aria-valuenow', '45')
  act(() => vi.advanceTimersByTime(6_000))
  expect(countdown).toHaveAttribute('aria-valuenow', '0')
  expect(countdown).toHaveAttribute('aria-valuetext', 'Sending in 0 s')

  fireEvent.click(screen.getByRole('button', { name: 'Finish' }))
  expect(screen.queryByRole('progressbar')).toBeNull()
  expect(vi.getTimerCount()).toBe(1)
  expect(screen.getByRole('status')).toHaveTextContent('Finished')
})

it('hides and disables older cards when collapsed, then dismisses only the chosen card', () => {
  render(<Fixture />)
  fireEvent.click(screen.getByRole('button', { name: 'First' }))
  fireEvent.click(screen.getByRole('button', { name: 'Second' }))
  const stack = within(screen.getByRole('region', { name: 'Notifications' }))

  expect(stack.getAllByRole('status').map(row => row.textContent)).toEqual(['Second saved'])
  expect(stack.getAllByRole('button', { name: 'Close notification' })).toHaveLength(1)
  fireEvent.click(stack.getByRole('button', { name: 'Expand notifications (2)' }))
  expect(stack.getAllByRole('status').map(row => row.textContent)).toEqual(['Second saved', 'First saved'])
  expect(stack.getByRole('button', { name: 'Collapse notifications (2)' })).toHaveAttribute('aria-expanded', 'true')
  const second = stack.getByText('Second saved').closest('article')!
  fireEvent.click(within(second).getByRole('button', { name: 'Close notification' }))

  expect(stack.getByRole('status')).toHaveTextContent('First saved')
  expect(stack.queryByRole('button', { name: /notifications \(2\)/ })).toBeNull()
  expect(stack.queryByText('Second saved')).toBeNull()
})
