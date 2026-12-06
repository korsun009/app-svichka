const { app, dialog, nativeImage, Tray } = require('electron')
const { readFileSync } = require('node:fs')
const { join } = require('node:path')
const { desktopNotices } = require('../../../src/main/desktop-notices')
const { DesktopTray } = require('../../../src/main/tray')

const dir = app.getPath('userData')
const profile = { name: 'work', displayName: 'Работа · резервная учётная запись команды', credentialStatus: 'ready' }
const state = { language: 'ru', runtime: { state: 'running' }, profiles: [profile], pendingProfileLogin: false }
const updates = { get: () => ({}), subscribe: () => () => {} }
let menu
const setMenu = Tray.prototype.setContextMenu
Tray.prototype.setContextMenu = function (value) {
  menu = value
  return setMenu.call(this, value)
}
dialog.showMessageBox = async () => ({ response: 1 })
app.on('window-all-closed', () => {})
app.whenReady().then(() => {
  const deadline = Date.now() + 20000
  const backend = {
    canAdmitRequests: true,
    async invoke(command) {
      if (command === 'getDesktopState') return { ok: true, data: state }
      if (command === 'getResetAnnouncements') return { ok: true, data: { current: [] } }
      if (command === 'startProfileSwitch') return { ok: true, data: { operationId: 'switch' } }
      if (command !== 'getSwitchStatus') throw Error('Unexpected fixture command ' + command)
      const phase = readFileSync(join(dir, 'phase'), 'utf8')
      return { ok: true, data: { phase, deadline, durationMs: 20000, ...(phase === 'incomplete' ? {
        chats: [{ id: 'one', title: 'Сборка', state: 'sent' }, { id: 'two', title: 'Сборка', state: 'unavailable' }]
      } : {}) } }
    }
  }
  const notices = desktopNotices(dir, () => undefined, () => 'ru', backend, updates, async () => {}, true)
  const tray = new DesktopTray(nativeImage.createEmpty(), backend, state, {
    updateState: updates.get, refresh() {}, watchSwitch: notices.watchSwitch,
    open() {}, quit() {}, checkUpdate() {}, applyUpdate() {}
  })
  app.once('before-quit', () => { tray.dispose(); notices.stop() })
  tray.start()
  // Select the real context-menu item without opening the host's tray on the user's desktop.
  const item = menu.items.flatMap(row => row.submenu?.items ?? []).find(row => row.label === profile.displayName)
  if (!item?.enabled) throw Error('Synthetic profile missing from the tray')
  item.click()
})
