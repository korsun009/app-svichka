import { useId, useLayoutEffect, useRef, useState, type CSSProperties, type KeyboardEvent } from 'react'
import { createPortal } from 'react-dom'
import { Check, ChevronDown } from 'lucide-react'

interface Props<T extends string> {
  label: string
  value: T
  options: readonly { value: T; label: string }[]
  onChange: (value: T) => void
  disabled?: boolean
}

export function Dropdown<T extends string>({ label, value, options, onChange, disabled }: Props<T>) {
  const id = useId()
  const trigger = useRef<HTMLButtonElement>(null)
  const list = useRef<HTMLDivElement>(null)
  const search = useRef({ text: '', last: 0 })
  const selected = Math.max(0, options.findIndex(option => option.value === value))
  const [active, setActive] = useState<number | null>(null)
  const [style, setStyle] = useState<CSSProperties>({})
  const open = active !== null && !disabled && options.length > 0
  useLayoutEffect(() => {
    if (!open || !trigger.current) return
    const button = trigger.current
    function position() {
      const box = button.getBoundingClientRect()
      const width = Math.min(Math.max(180, box.width), window.innerWidth - 16)
      const above = box.top - 10
      const below = window.innerHeight - box.bottom - 10
      const upwards = below < Math.min(244, options.length * 36 + 8) && above > below
      setStyle({
        width, maxHeight: Math.max(32, Math.min(244, upwards ? above : below)),
        left: Math.max(8, Math.min(box.right - width, window.innerWidth - width - 8)),
        ...(upwards ? { bottom: window.innerHeight - box.top + 4 } : { top: box.bottom + 4 })
      })
    }
    function dismiss(event: PointerEvent) {
      if (!button.contains(event.target as Node) && !list.current?.contains(event.target as Node)) setActive(null)
    }
    function scroll(event: Event) { if (!list.current?.contains(event.target as Node)) position() }
    position()
    window.addEventListener('resize', position)
    document.addEventListener('scroll', scroll, true)
    document.addEventListener('pointerdown', dismiss, true)
    return () => {
      window.removeEventListener('resize', position)
      document.removeEventListener('scroll', scroll, true)
      document.removeEventListener('pointerdown', dismiss, true)
    }
  }, [open, options.length])
  useLayoutEffect(() => {
    if (open && active !== null) list.current?.children[active]?.scrollIntoView?.({ block: 'nearest' })
  }, [open, active, style])
  function choose(index: number) {
    setActive(null)
    if (options[index] && options[index].value !== value) onChange(options[index].value)
    trigger.current?.focus({ preventScroll: true })
  }
  function keyboard(event: KeyboardEvent<HTMLButtonElement>) {
    if (event.altKey || event.ctrlKey || event.metaKey) return
    switch (event.key) {
      case 'Enter':
      case ' ':
        event.preventDefault()
        if (open && active !== null) choose(active)
        else setActive(selected)
        return
      case 'Escape':
        if (open) { event.preventDefault(); event.stopPropagation(); setActive(null) }
        return
      case 'ArrowDown':
      case 'ArrowUp':
        event.preventDefault()
        setActive(open && active !== null
          ? Math.max(0, Math.min(options.length - 1, active + (event.key === 'ArrowDown' ? 1 : -1))) : selected)
        return
      case 'Home':
      case 'End':
        event.preventDefault()
        setActive(event.key === 'Home' ? 0 : options.length - 1)
        return
      default:
        if (event.key.length !== 1) return
        const now = performance.now()
        const text = ((now - search.current.last < 650 ? search.current.text : '') + event.key).toLocaleLowerCase()
        search.current = { text, last: now }
        const index = options.findIndex(option => option.label.toLocaleLowerCase().startsWith(text))
        if (index >= 0) { event.preventDefault(); setActive(index) }
    }
  }

  return <>
    <button ref={trigger} type="button" className="dropdown-trigger" role="combobox"
      aria-label={label} aria-haspopup="listbox" aria-expanded={open} aria-controls={open ? id : undefined}
      aria-activedescendant={open ? id + '-' + active : undefined} value={value}
      disabled={disabled || !options.length} onClick={() => setActive(open ? null : selected)}
      onBlur={() => setActive(null)} onKeyDown={keyboard}>
      <span>{options[selected]?.label}</span><ChevronDown size={15} aria-hidden="true" />
    </button>
    {open && createPortal(
      <div id={id} role="listbox" ref={list} aria-label={label} className="dropdown-menu" style={style}>
        {options.map((option, index) => <div key={option.value} id={id + '-' + index} role="option"
          aria-selected={value === option.value} data-active={index === active} data-value={option.value}
          onMouseDown={event => event.preventDefault()} onClick={event => { event.preventDefault(); choose(index) }}>
          <span>{option.label}</span>{value === option.value && <Check size={15} aria-hidden="true" />}
        </div>)}
      </div>, trigger.current?.closest('dialog') ?? document.body)}
  </>
}
