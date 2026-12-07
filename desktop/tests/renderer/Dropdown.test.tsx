import { useState } from 'react'
import { fireEvent, render, screen } from '@testing-library/react'
import { expect, it, vi } from 'vitest'
import { Dropdown } from '../../src/renderer/src/Dropdown'

const options = [{ value: 'blue', label: 'Blue' }, { value: 'gold', label: 'Gold' }, { value: 'green', label: 'Green' }]

it('keeps focus on the combobox and only commits the active item on acceptance', () => {
  function Example() {
    const [value, setValue] = useState('blue')
    return <Dropdown label="Color" value={value} options={options} onChange={setValue} />
  }
  render(<Example />)
  const trigger = screen.getByRole('combobox', { name: 'Color' })
  trigger.focus()
  fireEvent.keyDown(trigger, { key: 'ArrowDown' })
  fireEvent.keyDown(trigger, { key: 'End' })
  expect(trigger.getAttribute('aria-activedescendant')).toBe(screen.getByRole('option', { name: 'Green' }).id)
  fireEvent.keyDown(trigger, { key: 'Escape' })
  expect(trigger).toHaveTextContent('Blue')
  fireEvent.keyDown(trigger, { key: 'g' })
  fireEvent.keyDown(trigger, { key: 'Enter' })
  expect(trigger).toHaveTextContent('Gold')
  expect(trigger).toHaveFocus()
  expect(screen.queryByRole('listbox')).toBeNull()
})

it('closes on an outside pointer and disables the chooser during a save', () => {
  const change = vi.fn()
  const props = { label: 'Color', value: 'blue', options, onChange: change }
  const { rerender } = render(<Dropdown {...props} />)
  const trigger = screen.getByRole('combobox', { name: 'Color' })
  fireEvent.click(trigger)
  expect(screen.getByRole('option', { name: 'Blue' })).toHaveAttribute('aria-selected', 'true')
  fireEvent.pointerDown(document.body)
  expect(screen.queryByRole('listbox')).toBeNull()
  rerender(<Dropdown {...props} disabled />)
  expect(trigger).toBeDisabled()
  expect(change).not.toHaveBeenCalled()
})
