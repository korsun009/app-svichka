const { app, BrowserWindow, session } = require('electron')
const { join } = require('node:path')

app.setPath('userData', process.env.CODEX_SWITCHER_VISUAL_USER_DATA)
app.setPath('sessionData', process.env.CODEX_SWITCHER_VISUAL_USER_DATA)
app.whenReady().then(() => {
  const rendererSession = session.fromPartition('visual-fixture')
  rendererSession.webRequest.onBeforeRequest(
    { urls: ['http://*/*', 'https://*/*', 'ws://*/*', 'wss://*/*'] },
    (_details, respond) => respond({ cancel: true })
  )
  const window = new BrowserWindow({
    width: 900,
    height: 560,
    minWidth: 730,
    minHeight: 480,
    show: false,
    frame: false,
    autoHideMenuBar: true,
    backgroundColor: '#18191c',
    webPreferences: {
      session: rendererSession,
      preload: join(__dirname, 'visual-preload.cjs'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      spellcheck: false,
      backgroundThrottling: false
    }
  })
  window.once('ready-to-show', () => window.showInactive())
  void window.loadFile(process.env.CODEX_SWITCHER_VISUAL_RENDERER ?? join(__dirname, '../../out/renderer/index.html'))
})
app.on('window-all-closed', () => app.quit())
