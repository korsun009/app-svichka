import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'

const css = readFileSync(resolve(process.cwd(), 'src/renderer/src/styles.css'), 'utf8')

describe('renderer theme CSS', () => {
  it('uses semantic tokens for both themes', () => {
    expect(css).toMatch(/:root\[data-theme=["']light["']\]\s*\{[^}]*--surface:/s)
    expect(css).toMatch(/\.status-pill\s*\{[^}]*background:\s*var\(--surface-hover\)/s)
    expect(css).toMatch(/\.limit-meter__track\s*\{[^}]*background:\s*var\(--progress-track\)/s)
    expect(css).toMatch(/\.notification-card--success\s*\{[^}]*--notice-color:\s*var\(--green\)/s)
    expect(css).toMatch(/\.error-banner\s*\{[^}]*background:\s*var\(--red-bg\)/s)
  })

  it('uses an outer compatibility outline independent from the runtime border', () => {
    expect(css).toMatch(/\.runtime-card--running\s*\{[^}]*border-color:\s*var\(--green-line\)/s)
    expect(css).toMatch(/\.runtime-card--unverified\s*\{[^}]*outline:[^}]*var\(--violet\)/s)
  })
})
