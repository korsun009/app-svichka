import { createRequire } from 'node:module'
import { describe, expect, it } from 'vitest'

const require = createRequire(import.meta.url)
const { addDialogTranslations, dialogResources } = require('../../build/msi-dialogs.cjs')
const { translations } = require('../../build/installer-locales.cjs')
const source = '<Product UpgradeCode="unchanged"><MajorUpgrade DowngradeErrorMessage=\'old message\'/>  </Product>'

describe('native Windows Installer localization', () => {
  it('uses the same WiX control references in all supported languages', () => {
    const resources = dialogResources()
    const product = addDialogTranslations(source)
    expect(resources).toContain('Codepage="65001"')
    expect(resources).toContain('<String Id="WixUINext">[SvUiNext]</String>')
    expect(resources).toContain('<String Id="InstallScopeDlgTitle">{\\WixUI_Font_Title}[SvUiScopeTitle]</String>')
    expect(resources).toContain('<String Id="WelcomeDlgTitle">{\\WixUI_Font_Bigger}[SvUiWelcomeTitle]</String>')
    expect(product).toContain('<Product UpgradeCode="unchanged">')
    expect(product).toContain('DowngradeErrorMessage="[SvUiDowngrade]"')
    for (const [locale, lcid] of [['ru', 1049], ['zh', 2052]] as const) {
      expect(product).toContain('UserLanguageID = ' + lcid)
      expect(Object.keys(translations(locale).msi).sort()).toEqual(Object.keys(translations('en').msi).sort())
      expect(product).toContain(translations(locale).msi.readyInstall)
    }
  })

  it('schedules first-install strings before showing UI and upgrade text after product detection', () => {
    const product = addDialogTranslations(source)
    expect(product).toContain('<Custom Action="SvUiPrepareru" Before="PrepareDlg">')
    expect(product).toContain('<Custom Action="SvUiTitlezh" Before="PrepareDlg">')
    expect(product).toContain('<Custom Action="SvUiScopeCurrenten" Before="ValidateProductID">')
    expect(product).not.toContain('<Property Id="SvUiScopeCurrent"')
    expect(product).toContain('<Custom Action="SvUiWelcomeTitleUpgrade" Before="CostFinalize">WIX_UPGRADE_DETECTED</Custom>')
    expect(product).toContain('Property="SvUiWelcomeBody" Value="[SvChanges]"')
    expect(product).toContain('Property="SvUiReadyCaption" Value="[SvUiReadyUpdate]"')
  })
})
