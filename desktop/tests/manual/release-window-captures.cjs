// Run from desktop with node tests/manual/release-window-captures.cjs <output-directory>.
const fs = require('node:fs/promises')
const os = require('node:os')
const path = require('node:path')
const { createRequire } = require('node:module')
const { spawn } = require('node:child_process')

async function capture() {
  const output = path.resolve(process.argv[2])
  const temp = await fs.mkdtemp(path.join(os.tmpdir(), 'svichka-release-capture-'))
  await fs.mkdir(output, { recursive: true })
  const viteRequire = createRequire(require.resolve('vite/package.json'))
  const entry = path.join(temp, 'capture.cjs')
  try {
    await viteRequire('esbuild').build({
      stdin: { contents: main.toString().replace(/^async function main\(\) /, 'async function run() ') + '\nrun().catch(e=>{ console.error(e);require("electron").app.exit(1) })', resolveDir: process.cwd() },
      outfile: entry, format: 'cjs', platform: 'node', bundle: true, external: ['electron'],
      plugins: [{ name: 'fixture-icon', setup(build) {
        build.onResolve({ filter: /icon\.ico\?asset$/ }, () => ({ path: 'icon', namespace: 'fixture' }))
        build.onLoad({filter: /.*/, namespace:'fixture'}, () => ({contents:'export default '+JSON.stringify(path.join(process.cwd(),'build/icon.ico'))}))
      }}]
    })
    await new Promise((resolve,reject) => {
      const proc = spawn(require('electron'), [entry, '--lang=ru'], {
        stdio: 'inherit', env: { ...process.env, SVICHKA_CAPTURE_OUT: output, SVICHKA_CAPTURE_TEMP: temp }
      })
      proc.on('error', reject)
      proc.on('exit', code => code === 0 ? resolve() : reject(new Error('Electron capture exited ' + code)))
    })
  } finally { await fs.rm(temp, {recursive:true, force:true, maxRetries:3}) }
}

async function main() {
  const { app, BrowserWindow } = require('electron')
  const fs = require('node:fs/promises')
  const path = require('node:path')
  const { setTimeout: sleep } = require('node:timers/promises')
  const { updateWindow } = require('./src/main/update-window')
  const { desktopNotices } = require('./src/main/desktop-notices')
  app.setPath('userData', process.env.SVICHKA_CAPTURE_TEMP)
  app.on('window-all-closed', () => {})
  await app.whenReady()
  // Keep the entire fixture off the user's desktop. capturePage requests its own frame.
  BrowserWindow.prototype.show = BrowserWindow.prototype.showInactive = function() {}
  async function save(win, name) {
    await sleep(350)
    const shot = await win.webContents.capturePage(undefined,{stayHidden:true})
    if (shot.isEmpty()) throw Error('Empty frame for ' + name)
    await fs.writeFile(path.join(process.env.SVICHKA_CAPTURE_OUT, name+'.png'),shot.toPNG())
  }
  const ui = await updateWindow('4.0.0')
  await save(ui.window,'updater-01-preparing')
  for (const [phase,percent] of [['downloading',31],['differential',65],['installing',null],['opening',null],['recovered',null]]) {
    ui.show(ui.copy[phase],percent,percent ? '12 МБ' : '')
    await save(ui.window,'updater-'+phase)
  }
  ui.window.destroy()
  let offer
  const updates = {
    subscribe(callback){offer=callback;return ()=>{}},
    get(){return {announcement:'4.0.0', notes:'Новое окно, сбросы и сохранение черновиков.'}}
  }
  let reset = true
  const deadline = Date.now() + 15000
  const backend = {invoke:async(command)=>command === 'getSwitchStatus' ? {ok:true,data:{phase:'waiting',deadline,durationMs:15000}} : ({ok:true,data:{current:reset?[{announcement:{id:'fixture',messages:{ru:[{text:'Объявлен дополнительный сброс. Время и источник доступны в карточке.'}]}}}]:[]}})}
  const prefsDir = process.env.SVICHKA_CAPTURE_TEMP
  let notices = desktopNotices(prefsDir,()=>undefined,()=>'ru',backend,updates,async()=>{},true)
  await sleep(450)
  await save(BrowserWindow.getAllWindows()[0], 'windows-reset')
  notices.stop(); reset=false
  notices=desktopNotices(prefsDir,()=>undefined,()=>'ru',backend,updates,async()=>{},true)
  offer()
  await save(BrowserWindow.getAllWindows()[0], 'windows-release')
  void notices.watchSwitch('fixture-switch', 'Рабочий', 'profiles.switched')
  await sleep(20)
  await save(BrowserWindow.getAllWindows()[0], 'windows-switch')
  notices.stop()
  app.quit()
}

if (require.main === module) capture().catch(reason => { console.error(reason);process.exitCode=1 })
