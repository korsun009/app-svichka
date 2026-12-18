import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { mkdir, readFile, writeFile } from 'node:fs/promises'

// The two runtimes only load files in their installation directory.
// Keep a single source of truth in paseo/ and stage the same adapter in both packages.
if (!process.argv[2]) throw new Error('node pi/package.mjs <target>')
const target = path.resolve(process.argv[2])
const source = fileURLToPath(new URL('../', import.meta.url))
const common = ['server/studio.mjs', 'shared/strings.mjs', 'shared/en.json', 'shared/ru.json', 'shared/zh.json']
const files = {
  pi: ['index.js', 'extension.mjs'],
  paseo: [
    'index.client.tsx',
    'index.server.ts',
    'client/panel.tsx',
    'client/web.ts',
    'shared/rpc.ts',
    'paseo-plugin.json'
  ]
}
const version = JSON.parse(await readFile(path.join(source, 'desktop/package.json'), 'utf8')).version
for (const app of ['paseo', 'pi']) {
  for (const relative of ['LICENSE', 'package.json', 'README.md', ...common, ...files[app]]) {
    const src = path.join(source, relative === 'LICENSE' ? '' : common.includes(relative) ? 'paseo' : app, relative)
    const dest = path.join(target, app, relative)
    if (path.resolve(src) === path.resolve(dest)) throw new Error('Choose a separate output directory')
    let data = await readFile(src, 'utf8')
    if (app === 'pi' && files.pi.includes(relative)) data = data.replaceAll("'../paseo/", "'./")
    if (relative === 'package.json') {
      const pkg = JSON.parse(data)
      if (pkg.version !== version) throw new Error(app + ' version differs from desktop')
      delete pkg.devDependencies
      delete pkg.scripts
      data = JSON.stringify(pkg, null, 2) + '\n'
    }
    await mkdir(path.dirname(dest), { recursive: true })
    await writeFile(dest, data)
  }
}
