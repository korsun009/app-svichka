import { readFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import { join, dirname } from 'node:path'
import { createRequire } from 'node:module'
import { describe, expect, it } from 'vitest'

interface PackageConfig {
  version: string
  repository: { url: string }
  scripts: { build: string; 'test:e2e': string; 'package:dir': string; 'package:win': string }
  build: {
    appId: string
    productName: string
    extraMetadata: { author: { name: string; url: string } }
    nsis: { guid: string; deleteAppDataOnUninstall: boolean; installerIcon: string; uninstallerIcon: string }
    publish: Array<{ provider: string; owner: string; repo: string; channel: string; releaseType: string }>
    extraResources: Array<{ from: string; to: string }>
    win: {
      icon: string
      artifactName: string
      signtoolOptions: { signingHashAlgorithms: string[]; rfc3161TimeStampServer: string }
      target: Array<{ target: string; arch: string[] }>
    }
  }
}

describe('release configuration', () => {
  it('ships the three original Svichka SVGs without altering their embedded artwork', () => {
    const originals = {
      'svichka-graphite.svg': '9c8e1b742578ec11d803622a233c0ce78030bd436f41ea066373055d69928668',
      'svichka-textile.svg': 'f099741851ffdf66d6cde925aa2050e38f9cdb2b923e5a424f955bcf14ca2364',
      'svichka-mono.svg': '9eeeabf1a45d4c24f3343adc589f015ce427e25ff4ff0aab302635140e9b893c'
    }
    for (const [file, digest] of Object.entries(originals)) {
      const source = readFileSync(join(process.cwd(), 'src/renderer/src/assets', file))
      expect(createHash('sha256').update(source).digest('hex')).toBe(digest)
    }
  })

  it('uses the same multi-resolution Graphite icon for Windows binaries, installers and uninstallers', () => {
    const config = JSON.parse(readFileSync(join(process.cwd(), 'package.json'), 'utf8')) as PackageConfig
    const icon = readFileSync(join(process.cwd(), config.build.win.icon))
    expect(config.build.nsis.installerIcon).toBe(config.build.win.icon)
    expect(config.build.nsis.uninstallerIcon).toBe(config.build.win.icon)
    expect(readFileSync(join(process.cwd(), '../codex-account-switcher/Assets/AppIcon.ico')).equals(icon)).toBe(true)
    expect(icon.readUInt16LE(2)).toBe(1) // ICO, not a cursor
    const sizes: number[] = []
    for (let frame = 0; frame < icon.readUInt16LE(4); frame++) {
      const offset = 6 + frame * 16
      expect(icon[offset]).toBe(icon[offset + 1])
      expect(icon.readUInt16LE(offset + 6)).toBe(32)
      sizes.push(icon[offset] || 256)
    }
    expect(sizes).toEqual(expect.arrayContaining([16, 20, 24, 28, 32, 40, 48, 64, 96, 128, 256]))
  })

  it('uses the same Svichka product name for desktop and worker binaries', () => {
    const config = JSON.parse(readFileSync(join(process.cwd(), 'package.json'), 'utf8')) as PackageConfig
    const worker = readFileSync(join(process.cwd(), '../codex-account-switcher/codex-account-switcher.csproj'), 'utf8')

    expect(config.build.productName).toBe('Svichka')
    expect(config.build.win.artifactName).toBe('Svichka-${version}-${arch}-Setup.${ext}')
    expect(worker).toContain('<Product>Svichka</Product>')
    expect(worker).toContain('<AssemblyName>Svichka.Worker</AssemblyName>')
    expect(worker).toContain('<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>')
  })

  it('routes every packaged desktop build through the mandatory local suite', () => {
    const config = JSON.parse(readFileSync(join(process.cwd(), 'package.json'), 'utf8')) as PackageConfig

    expect(config.scripts.build).toContain('../scripts/test-local.ps1')
    expect(config.scripts['test:e2e']).toContain('playwright.local.config.ts')
    expect(config.scripts['package:dir']).toMatch(/^pnpm build && /)
    expect(config.scripts['package:win']).toMatch(/^pnpm build && /)
  })

  it('keeps the established installer identity for the stable release', () => {
    const config = JSON.parse(readFileSync(join(process.cwd(), 'package.json'), 'utf8')) as PackageConfig

    const backend = readFileSync(join(process.cwd(), '../codex-account-switcher/codex-account-switcher.csproj'), 'utf8')
    expect(config.version).toMatch(/^\d+\.\d+\.\d+$/)
    expect(backend).toContain(`<Version>${config.version}</Version>`)
    expect(backend).toContain(`<AssemblyVersion>${config.version}.0</AssemblyVersion>`)
    expect(backend).toContain(`<FileVersion>${config.version}.0</FileVersion>`)
    expect(config.build.appId).toBe('app.codexaccountswitcher.desktop')
    // Electron Builder parses angle brackets as an email before applying extraMetadata.
    expect(config.build.extraMetadata.author).toEqual({ name: 'korsyn.<div>', url: 'https://korsyn.net/' })
    // UUID v5 generated for the first Electron installer. Never change after publication.
    expect(config.build.nsis.guid).toBe('46496e38-c773-566c-b0c4-a8505306ddae')
    expect(config.build.nsis.deleteAppDataOnUninstall).toBe(false)
    expect(config.build.win.signtoolOptions.signingHashAlgorithms).toEqual(['sha256'])
    expect(config.build.win.signtoolOptions.rfc3161TimeStampServer).toBe('http://timestamp.digicert.com')
    expect(config.build.publish).toEqual([
      expect.objectContaining({ provider: 'github', owner: 'korsun009', repo: 'app-svichka', channel: 'latest', releaseType: 'release' })
    ])
    expect(config.repository.url).toBe('https://github.com/korsun009/app-svichka.git')
  })

  it('packages the architecture-matched backend for every supported Windows format', () => {
    const config = JSON.parse(readFileSync(join(process.cwd(), 'package.json'), 'utf8')) as PackageConfig

    expect(config.build.extraResources).toContainEqual({
      from: '../artifacts/backend/${arch}',
      to: 'backend',
      filter: ['**/*']
    })
    expect(config.build.win.target).toEqual([
      { target: 'nsis', arch: ['x64', 'ia32'] },
      { target: 'msi', arch: ['x64', 'ia32'] }
    ])
    expect(config.scripts['package:dir']).toContain('--x64 --ia32')
    expect(config.scripts['package:win']).toContain('--win nsis msi --x64 --ia32')
  })

  it('upgrades NSIS only in the selected Windows installation scope', { timeout: 30_000 }, () => {
    const requireDesktop = createRequire(join(process.cwd(), 'package.json'))
    const requireBuilder = createRequire(requireDesktop.resolve('electron-builder/package.json'))
    const builder = dirname(requireBuilder.resolve('app-builder-lib/package.json'))
    const section = readFileSync(join(builder, 'templates/nsis/installSection.nsh'), 'utf8')
    expect(section).toContain('uninstallOldVersion SHELL_CONTEXT')
    expect(section).not.toContain('uninstallOldVersion HKEY_CURRENT_USER')
  })

  it('preserves the registered NSIS directory and sanitizes other destinations', () => {
    const script = readFileSync(join(process.cwd(), 'build/installer.nsh'), 'utf8')
    expect(script).toContain('ReadRegStr $0 SHELL_CONTEXT "${INSTALL_REGISTRY_KEY}" InstallLocation')
    expect(script).toContain('${AndIf} $0 == $INSTDIR')
    expect(script).toContain('Call instFilesPre')
  })
})
