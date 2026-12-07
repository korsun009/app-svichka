import { app, BrowserWindow } from 'electron'
import { resolveLanguage, translations } from '../renderer/src/locales/i18n'
import applicationIcon from '../../build/icon.ico?asset'
import type { TransferProgress } from './update-differential'

export async function updateWindow(version: string) {
  const locale = (app.getLocale() || 'en').slice(0, 2)
  const copy = translations[resolveLanguage(locale)].updater
  const window = new BrowserWindow({ width: 440, height: 204, frame: false, resizable: false, maximizable: false, minimizable: false, show: false,
    title: copy.title, icon: applicationIcon, backgroundColor: '#1c1d21', webPreferences: { contextIsolation: true, sandbox: true, nodeIntegration: false } })
  window.on('close', event => event.preventDefault())
  window.setMenuBarVisibility(false)
  window.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
  window.webContents.on('will-navigate', event => event.preventDefault())
  const svgFree = `<!doctype html><html><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
    <style>body{padding:24px;margin:0;font:15px 'Segoe UI',system-ui;color:#f6f2ec;background:repeating-linear-gradient(45deg,#242527 0 1px,#222325 1px 5px);height:100vh;box-sizing:border-box;border:1px solid #6b5344;-webkit-app-region:drag}
    h1{font-size:23px;margin:0 0 13px}p{margin:12px 0;color:#c6c6cd}
    progress{appearance:none;width:100%;height:6px;border:0;border-radius:4px;overflow:hidden}progress::-webkit-progress-bar{background:#47494c}progress::-webkit-progress-value{background:#ffab74}progress:indeterminate{background:linear-gradient(to right,#49494b,#ffab74,#49494b);background-size:200%;animation:sweep 1.4s linear infinite}@keyframes sweep{to{background-position:-200%}}small{color:#c6c6cd}</style></head>
    <body><h1>${copy.title} ${version}</h1><p id="step">${copy.preparing}</p><progress max="100"></progress><p><small id="bytes"></small></p></body></html>`
  await window.loadURL('data:text/html;charset=utf-8,' + encodeURIComponent(svgFree))
  window.show()
  let last = 0
  function show(step: string, percent: number | null = null, stats = '') {
    if (!window.isDestroyed()) void window.webContents.executeJavaScript(`
      document.querySelector('#step').textContent = ${JSON.stringify(step)};
      document.querySelector('#bytes').textContent = ${JSON.stringify(stats)};
      const bar = document.querySelector('progress');
      ${percent === null ? "bar.removeAttribute('value')" : 'bar.value = ' + Math.max(0, Math.min(100, percent))}
    `).catch(() => undefined)
  }
  function report(progress: TransferProgress) {
    if (Date.now() - last < 150 && progress.written !== progress.total && progress.written !== 0) return
    last = Date.now()
    show(copy[progress.mode === 'full' ? 'downloading' : 'differential'], progress.written / progress.total * 100,
      new Intl.NumberFormat(locale, { style: 'unit', unit: 'megabyte', maximumFractionDigits: 1 }).format(progress.network / 1_000_000))
  }
  return { window, copy, show, report }
}
