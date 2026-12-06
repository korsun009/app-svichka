import type { SwitchChatDetail } from '../shared/contracts'
import { chatResultRows } from '../shared/switch-notice'
import type { Translator } from '../renderer/src/locales/i18n'

export interface SwitchPopupContent {
  text: string
  detail?: string
  deadline?: number
  durationMs?: number
  chats?: SwitchChatDetail[]
  expanded?: boolean
}

export const escape = (s: string) =>
  s.replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]!)

export function switchPopupHtml(n: SwitchPopupContent, tr: Translator) {
  const remaining = Math.max(0, (n.deadline ?? 0) - Date.now())
  const seconds = Math.ceil(remaining / 1000)
  const fraction = Math.min(1, remaining / Math.max(1, n.durationMs ?? remaining))
  const countdown = n.deadline == null ? '' :
    '<p class="clock">' + escape(tr('notifications.countdown', { seconds: 'SECONDS' })).replace('SECONDS', '<b></b>') + '</p>' +
    '<div class="track"><i></i></div>'
  const details = n.chats?.length ? '<a href="https://notice.invalid/details" aria-expanded="' + Boolean(n.expanded) +
    '">!　' + escape(tr('notifications.chatResults')) + '</a>' +
    (n.expanded ? '<ul>' + chatResultRows(n.chats, tr).map(row =>
      '<li><strong>' + escape(row.title) + '</strong><br>' + escape(row.detail) + '</li>').join('') + '</ul>' : '') : ''
  return `<!doctype html><meta charset=utf-8><meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
    <style>*{box-sizing:border-box}body{margin:0;padding:11px 14px;font:14px/1.45 "Segoe UI",sans-serif;
    background:#252529;color:#f8f6f1;border:1px solid #69503f;overflow-wrap:anywhere}
    header{display:flex;align-items:center;justify-content:space-between;color:#ffac78;font-weight:600}
    a{color:#ffac78;text-decoration:none}header a{padding:0 4px;color:#c5bdb7;font-size:17px}
    h1{font-size:15px;margin:6px 0 2px}p,ul{margin:0}ul{padding:4px 0 0 16px}li+li{margin-top:4px}
    p+a{display:inline-block;margin-top:5px}.clock{margin-top:4px}
    @property --remaining{syntax:'<integer>';initial-value:0;inherits:false}
    .clock b{--remaining:${seconds};counter-reset:secs var(--remaining);animation:tick ${seconds}s steps(${Math.max(1, seconds)},end) ${remaining-seconds*1000}ms forwards}
    .clock b:before{content:counter(secs)}@keyframes tick{to{--remaining:0}}
    .track{height:3px;margin-top:7px;background:#4b403a}.track i{display:block;height:100%;background:#ffac78;
    transform:scaleX(${fraction});transform-origin:left;animation:drain ${remaining}ms linear forwards}@keyframes drain{to{transform:scaleX(0)}}</style>
    <header>Svichka <a href="https://notice.invalid/close" aria-label="${escape(tr('common.closeNotice'))}">×</a></header>
    <h1>${escape(n.text)}</h1>${n.detail ? '<p>' + escape(n.detail) + '</p>' : ''}${countdown}${details}`
}
