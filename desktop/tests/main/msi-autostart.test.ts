import { createRequire } from 'node:module'
import { expect, it } from 'vitest'

const { addAutostartCleanup } = createRequire(import.meta.url)('../../build/msi-autostart.cjs') as {
  addAutostartCleanup: (xml: string) => string
}

it.each(['', '<InstallExecuteSequence><Custom Action="open" After="InstallFinalize" /></InstallExecuteSequence>'])(
  'registers one cleanup action only for ordinary uninstall before replacing files (%s)', sequence => {
    const xml = `<Wix><Product><File Name="Switcher.exe" Id="mainExecutable" />${sequence}  </Product></Wix>`
    const result = addAutostartCleanup(xml)
    expect(result.match(/<InstallExecuteSequence>/g)).toHaveLength(1)
    expect(result).toContain('FileKey="mainExecutable" ExeCommand="--switcher-clear-autostart"')
    expect(result).toContain('Before="RemoveFiles">REMOVE = "ALL" AND NOT UPGRADINGPRODUCTCODE AND NOT SWITCHERUPDATEROLLBACK')
    expect(result).toContain('Return="ignore"')
  }
)

it('fails the build when the upstream MSI template no longer exposes the owned executable', () => {
  expect(() => addAutostartCleanup('<Wix><Package/></Wix>')).toThrow('installer format changed')
})
