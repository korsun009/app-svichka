import { BrowserWindow, ipcMain, screen, type IpcMainInvokeEvent, type WebContents } from 'electron'
import { readFileSync, writeFileSync, renameSync } from 'node:fs'
import { join } from 'node:path'
import type { SwitchStatus } from '../shared/contracts'
import { switchNotice, type SwitchResultKey } from '../shared/switch-notice'
import { defaultNoticePreferences, noticeKinds, type NoticeKind } from '../shared/desktop-notices'
import { createTranslator, type Language } from '../renderer/src/locales/i18n'
import type { BackendClient } from './backend-client'
import type { UpdateManager } from './update-manager'

interface Notice {
  kind: NoticeKind
  id: string
  text: string
  detail?: string
  deadline?: number
  done?: boolean
}
interface Reset {
  announcement: { id: string; messages: Record<string, { text: string }[]> }
}
const escape = (s: string) =>
  s.replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]!)
export function desktopNotices(
  dir: string,
  main: () => WebContents | undefined,
  lang: () => Language,
  backend: BackendClient,
  updates: UpdateManager,
  open: () => Promise<void>,
  background: boolean
) {
  const path = join(dir, 'desktop-notices-v1.json')
  let prefs = { ...defaultNoticePreferences }
  let seen = new Set<string>()
  try {
    const saved = JSON.parse(readFileSync(path, 'utf8'))
    for (const k of noticeKinds) if (typeof saved[k] === 'boolean') prefs[k] = saved[k]
    if (Array.isArray(saved.seen)) seen = new Set(saved.seen.filter((v: unknown) => typeof v === 'string').slice(-2000))
  } catch {
    /* First launch. */
  }
  const save = () => {
    writeFileSync(path + '.tmp', JSON.stringify({ ...prefs, seen: [...seen].slice(-2000) }))
    renameSync(path + '.tmp', path)
  }
  const queue = new Map<string, Notice>()
  let window: BrowserWindow | null = null
  let showing: Notice | undefined
  let expiry: ReturnType<typeof setTimeout> | undefined
  let lastRelease: string | null = null
  let requestedReset: string | null = null
  let disposed = false
  const clear = () => {
    clearTimeout(expiry)
    const old = window
    window = null
    showing = undefined
    old?.destroy()
  }
  const next = () => {
    clear()
    const first = queue.values().next().value
    if (first) {
      queue.delete(first.id)
      show(first)
    }
  }
  const action = async (name: string) => {
    const notice = showing
    if (!notice) return
    if (notice.kind === 'updates' && (name === 'later' || name === 'close')) await updates.dismiss(notice.id)
    if (notice.kind === 'updates' && name === 'update') {
      const state = await updates.start()
      if (state.phase === 'error' && updates.get().announcement === notice.id) {
        show({ ...notice, detail: createTranslator(lang())('updater.failed') })
        return
      }
    }
    if (notice.kind === 'resets') {
      if (name === 'open') {
        requestedReset = notice.id
        await open()
        main()?.send('notices:open-reset')
      }
      seen.add(notice.id)
      save()
    }
    if (showing?.id === notice.id) next()
  }
  function show(n: Notice) {
    if (disposed || !prefs[n.kind]) return
    if (showing && showing.id !== n.id) {
      if (n.kind === 'switches' && showing.kind !== 'switches') {
        queue.set(showing.id, showing)
        clear()
      } else {
        queue.set(n.id, n)
        return
      }
    }
    const tr = createTranslator(lang())
    if (!window) {
      const area = screen.getDisplayNearestPoint(screen.getCursorScreenPoint()).workArea
      const w = Math.min(360, area.width),
        h = Math.min(226, area.height)
      window = new BrowserWindow({
        width: w,
        height: h,
        x: area.x + area.width - w - 12,
        y: area.y + area.height - h - 12,
        frame: false,
        resizable: false,
        alwaysOnTop: true,
        skipTaskbar: true,
        show: false,
        backgroundColor: '#202126',
        webPreferences: { sandbox: true, contextIsolation: true, nodeIntegration: false, javascript: false }
      })
      window.removeMenu()
      window.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
      window.webContents.on('will-navigate', (e, url) => {
        e.preventDefault()
        const match = /^https:\/\/notice\.invalid\/(close|later|update|open)$/.exec(url)
        if (match) void action(match[1]).catch(() => {})
      })
    }
    showing = n
    const btn = (name: string, text: string) => '<a href="https://notice.invalid/' + name + '">' + escape(text) + '</a>'
    const html =
      '<!doctype html><meta charset=utf-8><meta http-equiv="Content-Security-Policy" content="default-src &#39;none&#39;; style-src &#39;unsafe-inline&#39;"><style>@keyframes drain{to{transform:scaleX(0)}}*{box-sizing:border-box}body{margin:0;padding:16px 19px;font:14px system-ui;background:#202126;color:#f8f6f1;border:1px solid #69503f;height:100vh;display:flex;flex-direction:column;gap:8px}header{color:#ffac78;font-weight:700;display:flex;justify-content:space-between}a{color:inherit;text-decoration:none;padding:4px 9px;border:1px solid #6f6259;border-radius:6px}header a{border:0}p{margin:0;white-space:pre-wrap;overflow:auto;flex:1}footer{display:flex;gap:8px}footer a:first-child{background:#ffac78;color:#201810}</style><header>Svichka · ' +
      escape(tr(('v4.' + n.kind) as 'v4.updates')) +
      btn('close', '×') +
      '</header><strong>' +
      escape(n.text) +
      '</strong><p>' +
      escape(n.detail ?? '') +
      '</p>' +
      (n.deadline && n.deadline>Date.now() ? '<div aria-hidden="true" style="height:3px;background:#ffac78;transform-origin:left;animation:drain ' + Math.min(n.deadline-Date.now(),120000) + 'ms linear forwards"></div>' : '') +
      '<footer>' +
      (n.kind === 'updates'
        ? btn('update', tr('settings.updateAction')) + btn('later', tr('v4.remindLater'))
        : n.kind === 'resets'
          ? btn('open', tr('v4.open'))
          : '') +
      '</footer>'
    const current = window
    void current
      .loadURL('data:text/html;charset=utf-8,' + encodeURIComponent(html))
      .then(() => {
        if (current === window) current.showInactive()
      })
      .catch(() => {})
    clearTimeout(expiry)
    if (n.kind === 'switches' && n.done) expiry = setTimeout(next, 20_000)
  }
  const trusted = (event: IpcMainInvokeEvent) => {
    const sender = main()
    if (!sender || sender !== event.sender || !event.senderFrame || event.senderFrame !== sender.mainFrame) {
      throw Error('Unknown window')
    }
  }
  ipcMain.handle('notices:take-reset', (event) => {
    trusted(event)
    const target = requestedReset
    requestedReset = null
    return target
  })
  ipcMain.handle('notices:get', (e) => {
    trusted(e)
    return prefs
  })
  ipcMain.handle('notices:set', (e, k: NoticeKind, v: boolean) => {
    trusted(e)
    if (!noticeKinds.includes(k) || typeof v !== 'boolean') throw Error('Invalid preference')
    prefs = { ...prefs, [k]: v }
    save()
    if (!v) {
      for (const [id, n] of queue) if (n.kind === k) queue.delete(id)
      if (showing?.kind === k) next()
    }
    if (k === 'updates' && v) {
      lastRelease = null
      offer()
    }
    return prefs
  })
  function offer() {
    const state = updates.get(),
      id = state.announcement
    if (lastRelease === id) return
    if (lastRelease) {
      queue.delete(lastRelease)
      if (showing?.kind === 'updates' && showing.id === lastRelease) next()
    }
    lastRelease = id
    if (!id) return
    show({
      kind: 'updates',
      id,
      text: createTranslator(lang())('settings.updateNotice', { version: id }),
      detail: state.notes
    })
  }
  const unsub = updates.subscribe(offer)
  let pending = false
  async function resets() {
    if (!prefs.resets || pending || disposed) return
    pending = true
    try {
      const response = await backend.invoke<{ current: Reset[] }>('getResetAnnouncements')
      if (!response.ok || !Array.isArray(response.data?.current)) return
      const current = new Set(response.data.current.map((row) => row.announcement.id))
      for (const [id, n] of queue) if (n.kind === 'resets' && !current.has(id)) queue.delete(id)
      if (showing?.kind === 'resets' && !current.has(showing.id)) next()
      for (const row of response.data.current) {
        const a = row.announcement
        if (seen.has(a.id) || showing?.id === a.id || queue.has(a.id)) continue
        show({
          kind: 'resets',
          id: a.id,
          text: createTranslator(lang())('v4.newReset'),
          detail: (a.messages[lang()] ?? a.messages.en ?? []).map((x) => x.text).join('')
        })
      }
    } catch {
      /* Retry on the next poll. */
    } finally {
      pending = false
    }
  }
  const timer = background ? setInterval(() => void resets(), 30000) : undefined
  if (background) void resets()
  return {
    switchFailed(name: string) {
      if (background) show({ id: 'switch-failed', kind: 'switches', text: createTranslator(lang())('notifications.failed', { name }), done: true })
    },
    async watchSwitch(id: string, name: string, resultKey: SwitchResultKey) {
      let recovering = false
      let previous = ''
      let failures = 0
      while (!disposed) {
        try {
          const result = await backend.invoke<SwitchStatus>('getSwitchStatus', { operationId: id })
          if (disposed) return
          const t = createTranslator(lang())
          if (result.error === 'switch.unknownOperation') {
            if (background) show({ id, kind: 'switches', text: t('notifications.unknown', { name }), done: true })
            return
          }
          if (!result.ok || !result.data) throw new Error('Switch status unavailable')
          const content = switchNotice(result.data, name, resultKey, recovering, t)
          recovering ||= Boolean(content.pinned && result.data.phase !== 'starting')
          const signature = JSON.stringify(content)
          if (background && signature !== previous) {
            show({ id, kind: 'switches', text: content.message, done: !content.pinned, deadline: content.countdown?.deadline })
          }
          previous = signature
          if (!content.pinned) return
          failures = 0
        } catch {
          if (++failures === 3 && background && !disposed) {
            show({ id, kind: 'switches', text: createTranslator(lang())('notifications.disconnected', { name }) })
            previous = ''
          }
        }
        await new Promise(resolve => setTimeout(resolve, failures >= 3 ? 2500 : 500))
      }
    },
    stop() {
      disposed = true
      clearInterval(timer)
      unsub()
      clear()
      for (const k of ['notices:get', 'notices:set', 'notices:take-reset']) ipcMain.removeHandler(k)
    }
  }
}
