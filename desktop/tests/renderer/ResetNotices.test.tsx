import { renderHook, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import type { NoticeContent } from '../../src/renderer/src/Notifications'
import { createTranslator } from '../../src/renderer/src/locales/i18n'
import { useResetNotices } from '../../src/renderer/src/useResetNotices'

afterEach(() => {
  localStorage.clear()
  vi.unstubAllGlobals()
})

it('rechecks a reset before opening it from the in-app notice', async () => {
  const put = vi.fn<(id: string, notice: NoticeContent) => void>()
  const open = vi.fn(), dismiss = vi.fn()
  const invoke = vi.fn().mockResolvedValueOnce({ ok: true, data: {
    current: [{ announcement: { id: 'fixture', messages: { en: [{ text: 'Fixture reset' }] } } }]
  } }).mockResolvedValue({ ok: true, data: { current: [] } })
  vi.stubGlobal('codexSwitcher', { invoke })
  const translate = createTranslator('en')
  renderHook(() => useResetNotices(true, 'en', translate, put, dismiss, open))
  await waitFor(() => expect(put).toHaveBeenCalledOnce())
  await put.mock.calls[0][1].action!.run()
  expect(open).not.toHaveBeenCalled()
  expect(dismiss).toHaveBeenCalledWith('reset:fixture')
})
