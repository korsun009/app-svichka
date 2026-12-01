import { readFileSync } from 'node:fs'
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
    nsis: { guid: string; deleteAppDataOnUninstall: boolean }
    publish: Array<{ provider: string; owner: string; repo: string; channel: string; releaseType: string }>
    extraResources: Array<{ from: string; to: string }>
    win: {
      artifactName: string
      signtoolOptions: { signingHashAlgorithms: string[]; rfc3161TimeStampServer: string }
      target: Array<{ target: string; arch: string[] }>
    }
  }
}

describe('release configuration', () => {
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

  it('upgrades NSIS only in the selected Windows installation scope', () => {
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
