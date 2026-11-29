const { app, BrowserWindow } = require('electron')
const { join } = require('node:path')

app.setPath('userData', process.env.CODEX_SWITCHER_VISUAL_USER_DATA)
app.whenReady().then(() => {
  const window = new BrowserWindow({
    width: 900,
    height: 560,
    minWidth: 730,
    minHeight: 480,
    show: false,
    autoHideMenuBar: true,
    backgroundColor: '#18191c',
    webPreferences: {
      preload: join(__dirname, 'visual-preload.cjs'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      backgroundThrottling: false
    }
  })
  window.once('ready-to-show', () => window.showInactive())
  void window.loadFile(process.env.CODEX_SWITCHER_VISUAL_RENDERER ?? join(__dirname, '../../out/renderer/index.html'))
})
app.on('window-all-closed', () => app.quit())
