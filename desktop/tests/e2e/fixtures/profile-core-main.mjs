import { app, dialog, session, shell } from 'electron'
import { appendFileSync, existsSync, readFileSync } from 'node:fs'
import { basename, isAbsolute, join } from 'node:path'

const root = process.env.CODEX_SWITCHER_CORE_ROOT ?? ''
if (!isAbsolute(root) || !basename(root).startsWith('profile-core-') ||
    readFileSync(join(root, 'fixture.marker'), 'utf8') !== 'profile-core-v1' ||
    process.env.CODEX_SWITCHER_E2E !== '1' ||
    process.env.CODEX_SWITCHER_E2E_USER_DATA !== join(root, 'electron') ||
    process.env.APPDATA !== join(root, 'roaming') ||
    process.env.LOCALAPPDATA !== join(root, 'local') ||
    process.env.CODEX_HOME !== join(root, '.codex') ||
    process.env.CODEX_SWITCHER_DATA_DIR !== join(root, 'database') ||
    basename(process.env.CODEX_SWITCHER_BACKEND ?? '') !== 'ProfileCoreBackend.exe' ||
    !existsSync(process.env.CODEX_SWITCHER_BACKEND) ||
    process.env.ELECTRON_RENDERER_URL) {
  throw new Error('Core E2E requires isolated data paths and a local backend fixture.')
}

// Keep native error dialogs inside the isolated test. The test runner records them and fails.
dialog.showErrorBox = (title, message) => {
  const report = `[Svichka fixture] Native error dialog: ${title}: ${message}\n`
  appendFileSync(join(root, 'fixture-errors.log'), report)
  process.stderr.write(report)
}
process.on('uncaughtExceptionMonitor', error => {
  appendFileSync(join(root, 'fixture-errors.log'), `Uncaught main exception: ${error.stack ?? error.message}\n`)
})

app.setPath('appData', join(root, 'roaming'))
app.setPath('home', root)
app.setPath('userData', join(root, 'electron'))
app.setPath('sessionData', join(root, 'electron-session'))
app.setPath('crashDumps', join(root, 'crashes'))
app.setPath('recent', join(root, 'recent'))
app.setPath('temp', join(root, 'temp'))
app.setAppLogsPath(join(root, 'logs'))
app.commandLine.appendSwitch('disable-background-networking')
app.commandLine.appendSwitch('disable-component-update')
app.on('session-created', isolateSession)
void app.whenReady().then(() => isolateSession(session.defaultSession))
shell.openExternal = async () => { throw new Error('External URLs are disabled in core E2E.') }

function isolateSession(testSession) {
  testSession.webRequest.onBeforeRequest({ urls: ['http://*/*', 'https://*/*', 'ws://*/*', 'wss://*/*'] }, (_details, respond) => {
    respond({ cancel: true })
  })
}

await import('../../../out/main/index.js')
