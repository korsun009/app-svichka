import { escape, switchPopupHtml } from './switch-popup'
import { BrowserWindow, ipcMain, screen, type IpcMainInvokeEvent, type WebContents } from 'electron'
import { readFileSync, writeFileSync, renameSync } from 'node:fs'
import { join } from 'node:path'
import type { SwitchStatus, SwitchChatDetail } from '../shared/contracts'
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
  chats?: SwitchChatDetail[]
  expanded?: boolean
  expiresAt?: number
  durationMs?: number
}
interface Reset {
  announcement: { id: string; messages: Record<string, { text: string }[]> }
}
export function desktopNotices(
  dir: string,
  main: () => WebContents | undefined,
  lang: () => Language,
  backend: BackendClient,
  updates: UpdateManager,
  open: () => Promise<void>,
  background: boolean,
  notificationSeconds: () => number = () => 20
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
  let outageShown = false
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
    for (const first of queue.values()) {
      queue.delete(first.id)
      if (first.expiresAt != null && first.expiresAt <= Date.now()) continue
      show(first)
      break
    }
  }
  function withdrawMissingResets(current: Set<string>) {
    if (requestedReset && !current.has(requestedReset)) requestedReset = null
    for (const [id, n] of queue) if (n.kind === 'resets' && !current.has(id)) queue.delete(id)
    if (showing?.kind === 'resets' && !current.has(showing.id)) next()
  }
  async function currentResets() {
    const response = await backend.invoke<{ current: Reset[] }>('getResetAnnouncements')
    if (disposed || !response.ok || !Array.isArray(response.data?.current)) return
    const rows = response.data.current
    withdrawMissingResets(new Set(rows.map(row => row.announcement.id)))
    return rows
  }
  const action = async (name: string) => {
    const notice = showing
    if (!notice) return
    if (name === 'details' && notice.kind === 'switches' && notice.chats?.length) {
      show({ ...notice, expanded: !notice.expanded })
      return
    }
    if (notice.kind === 'updates' && (name === 'later' || name === 'close')) await updates.dismiss(notice.id)
    if (notice.kind === 'updates' && name === 'update') {
      const state = await updates.start()
      if (state.phase === 'error' && updates.get().announcement === notice.id) {
        const t = createTranslator(lang())
        show({ ...notice, detail: state.errorStage === 'permissions' ? t('settings.updatePermissionsError') :
          state.errorStage === 'prepare' ? t('settings.updatePrepareError') : t('updater.failed') })
        return
      }
    }
    if (notice.kind === 'resets') {
      if (name === 'open') {
        const rows = await currentResets()
        if (showing !== notice || !rows?.some(row => row.announcement.id === notice.id)) return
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
    // Synthetic offers stay inside the test renderer. No system windows in isolated runs.
    if (!background || disposed || !prefs[n.kind]) return
    if (n.kind === 'switches' && n.done && n.expiresAt == null) {
      const previous = showing?.id === n.id ? showing : queue.get(n.id)
      const identical = previous?.done && previous.text === n.text && previous.detail === n.detail &&
        JSON.stringify(previous.chats) === JSON.stringify(n.chats)
      n.expiresAt = identical ? previous.expiresAt : Date.now() + notificationSeconds() * 1000
    }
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
    const area = screen.getDisplayNearestPoint(screen.getCursorScreenPoint()).workArea
    const w = Math.min(360, area.width)
    const h = Math.min(n.kind === 'updates' && !n.detail?.trim() ? 160 : 226, area.height)
    const bounds = { width: w, height: h, x: area.x + area.width - w - 12, y: area.y + area.height - h - 12 }
    if (!window) {
      window = new BrowserWindow({
        ...bounds,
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
        const match = /^https:\/\/notice\.invalid\/(close|later|update|open|details)$/.exec(url)
        if (match) void action(match[1]).catch(() => {})
      })
    } else if (n.kind === 'updates') {
      // A short offer without notes can turn into a multiline error on retry.
      window.setBounds(bounds)
    }
    showing = n
    const btn = (name: string, text: string) => '<a href="https://notice.invalid/' + name + '">' + escape(text) + '</a>'
    let html =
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
    const width = Math.min(300, area.width)
    if (n.kind === 'switches') {
      html = switchPopupHtml(n, tr)
      window.setBounds({ x: area.x + area.width - width - 12, width })
    }
    const current = window
    void current
      .loadURL('data:text/html;charset=utf-8,' + encodeURIComponent(html))
      .then(async () => {
        if (current !== window || showing !== n) return
        if (n.kind === 'switches') {
          // Page scripts remain disabled. Only this fixed layout read runs in an isolated world.
          const measured: unknown = await current.webContents.executeJavaScriptInIsolatedWorld(100, [
            { code: 'document.body.offsetHeight' }
          ])
          if (current !== window || showing !== n) return
          const height = Math.min(area.height, Math.max(48, Number(measured) || 120))
          current.setBounds({ height, width, x: area.x + area.width - width - 12, y: area.y + area.height - height - 12 })
        }
        current.showInactive()
      })
      .catch(() => {})
    clearTimeout(expiry)
    if (n.expiresAt != null) expiry = setTimeout(next, Math.max(0, n.expiresAt - Date.now()))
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
    return target && currentResets().then(rows => rows?.some(row => row.announcement.id === target) ? target : null)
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
    if (k === 'github') {
      outageShown = false
      if (v) syncOutage()
    }
    if (k === 'updates' && v) {
      lastRelease = null
      offer()
    }
    return prefs
  })
  function syncOutage() {
    const offline = Boolean(updates.get().githubUnavailable)
    if (outageShown === offline) return
    outageShown = offline
    const id = 'github:unavailable'
    if (offline) {
      const t = createTranslator(lang())
      show({ kind: 'github', id, text: t('v4.githubOffline'), detail: t('v4.githubRetry') })
    } else {
      queue.delete(id)
      if (showing?.id === id) next()
    }
  }
  function offer() {
    syncOutage()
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
  syncOutage()
  let pending = false
  async function resets() {
    if (!prefs.resets || pending || disposed) return
    pending = true
    try {
      const rows = await currentResets()
      if (!rows) return
      for (const row of rows) {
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
  async function trackSwitch(id: string, name: string, resultKey: SwitchResultKey, released: () => void) {
    let recovering = false
    let previous = ''
    let failures = 0
    let detached = false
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
        if (result.data.phase === 'observing' && !detached) { detached = true; released() }
        const content = switchNotice(result.data, name, resultKey, recovering, t)
        recovering ||= Boolean(content.pinned && result.data.phase !== 'starting')
        const signature = JSON.stringify(content)
        if (background && signature !== previous) {
          const phase = result.data.phase
          const title = phase === 'waiting' || phase === 'sending' || phase === 'checking' || phase === 'rechecking'
            ? t(`notifications.popup_${phase}`) : t(content.tone === 'success' ? 'notifications.popup_complete' :
              content.tone === 'warning' ? 'notifications.popup_review' : 'v4.switches')
          const detail = content.pinned && phase !== 'starting' && phase !== 'observing' ? t(resultKey, { name }) : content.message
          show({ id, kind: 'switches', text: title, detail, done: !content.pinned, chats: content.chats,
            deadline: content.countdown?.deadline, durationMs: content.countdown?.durationMs })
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
      await new Promise(resolve => setTimeout(resolve, detached ? 5000 : failures >= 3 ? 2500 : 500))
    }
  }
  return {
    switchFailed(name: string) {
      if (background) show({ id: 'switch-failed', kind: 'switches', text: createTranslator(lang())('notifications.failed', { name }), done: true })
    },
    watchSwitch(id: string, name: string, resultKey: SwitchResultKey) {
      // A detached read keeps its notice alive while the tray can start another switch.
      return new Promise<void>((resolve, reject) => {
        void trackSwitch(id, name, resultKey, resolve).then(resolve, reject)
      })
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
