import { createRequire } from 'node:module'
import { expect, it } from 'vitest'

const { addDirectoryAction } = createRequire(import.meta.url)('../../build/msi-install-directory.cjs')

const scopeButton = (event: string, value: string, order: number) =>
  `<Publish Dialog="InstallScopeDlg" Control="Next" Event="${event}" Value="${value}" Order="${order}">1</Publish>`
const source = '<Product>' + scopeButton('DoAction', 'FindRelatedProducts', 5) +
  scopeButton('NewDialog', 'InstallDirDlg', 6) + scopeButton('NewDialog', 'InstallDirDlg', 7) + '  </Product>'

it('restores a directory from the newly selected scope before opening the editable path', () => {
  const wxs = addDirectoryAction(source, 'path with &/action.dll')
  expect(wxs).toContain('Property="WIX_UPGRADE_DETECTED" Value="{}" Order="5"')
  expect(wxs).toContain('Property="WIX_DOWNGRADE_DETECTED" Value="{}" Order="6"')
  expect(wxs).toContain(scopeButton('DoAction', 'FindRelatedProducts', 7))
  expect(wxs).toContain(scopeButton('DoAction', 'SvRestoreDirectory', 8))
  expect(wxs).toContain(scopeButton('NewDialog', 'InstallDirDlg', 9))
  expect(wxs).toContain(scopeButton('NewDialog', 'InstallDirDlg', 10))
  expect(wxs).toContain('Property="SvRequestedDirectory" Value="[APPLICATIONFOLDER]"')
  expect(wxs).toContain('SourceFile="path with &amp;/action.dll"')
  expect(wxs).not.toContain('InstallExecuteSequence')
})

it('rejects a changed upstream dialog sequence instead of silently losing the selected folder', () => {
  expect(() => addDirectoryAction(source.replace('Order="5"', 'Order="1"'), 'action.dll')).toThrow('scope dialog changed')
})
