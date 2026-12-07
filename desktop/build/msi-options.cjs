const { languages, translations } = require('./installer-locales.cjs')
const xml = (value) =>
  value.replaceAll('&', '&amp;').replaceAll('"', '&quot;').replaceAll('<', '&lt;').replaceAll('>', '&gt;')

// Generated from the same translations as the EXE. The standard MSI pages still own
// costing, elevation, the final confirmation, cancellation and rollback.
function addOptions(source) {
  const marker = '<UIRef Id="WixUI_InstallDir"/>'
  if (!source.includes(marker)) throw new Error('Expected the assisted MSI template.')
  const controls = []
  const properties = []
  const sequence = []
  const actions = []
  for (const [field, property] of Object.entries({
    welcome: 'SvWelcome',
    about: 'SvAbout',
    upgrade: 'SvUpgrade',
    changes: 'SvChanges',
    shortcuts: 'SvShortcuts',
    desktop: 'SvDesktopLabel',
    startMenu: 'SvMenuLabel'
  })) {
    properties.push('<Property Id="' + property + '" Value="' + xml(translations('en')[field]) + '"/>')
    for (const lang of ['ru', 'zh']) {
      const action = property + lang
      actions.push(
        '<CustomAction Id="' + action + '" Property="' + property + '" Value="' + xml(translations(lang)[field]) + '"/>'
      )
      sequence.push(
        '<Custom Action="' + action + '" Before="CostInitialize">UserLanguageID = ' + languages[lang] + '</Custom>'
      )
    }
  }
  for (const [id, prop] of [
    ['desktopShortcut', 'SVDESKTOP'],
    ['startMenuShortcut', 'SVMENU']
  ]) {
    const pattern = new RegExp('<Shortcut Id="' + id + '"[^>]*?(?:/>|>[\\s\\S]*?</Shortcut>)')
    const match = source.match(pattern)
    if (!match) throw new Error('Missing MSI shortcut ' + id)
    const directory = /Directory="([^"]+)"/.exec(match[0])[1]
    source = source.replace(match[0], '')
    const shortcut = match[0].replace('Advertise="yes"', 'Target="[#mainExecutable]"')
    const component =
      '<Component Id="Sv' +
      id +
      '" Directory="' +
      directory +
      '" Guid="' +
      (id === 'desktopShortcut' ? '1928293F-1548-440B-B679-D1C5540EFDF3' : '5BDD5731-A0DF-43E4-B82B-52FBC029FFEF') +
      '"><Condition>' +
      prop +
      '</Condition>' +
      shortcut +
      '<RegistryValue Root="HKCU" Key="Software\\Svichka\\Installer" Name="' +
      id +
      '" Type="integer" Value="1" KeyPath="yes"/></Component>'
    source = source.replace('</ComponentGroup>', component + '\n    </ComponentGroup>')
    properties.push('<Property Id="' + prop + '" Secure="yes" Value="1"/>')
  }
  for (const [id, y, field] of [
    ['Desk', 122, 'Desktop'],
    ['Menu', 145, 'Menu']
  ]) {
    controls.push(
      '<Control Id="' +
        id +
        '" Type="CheckBox" X="26" Y="' +
        y +
        '" Width="318" Height="18" Property="' +
        (id === 'Desk' ? 'SVDESKTOP' : 'SVMENU') +
        '" CheckBoxValue="1" Text="[Sv' +
        field +
        'Label]"/>'
    )
  }
  const screen =
    '<Dialog Id="SvOptionsDlg" Width="370" Height="270" Title="[ProductName] [ProductVersion]">' +
    '<Control Id="Brand" Type="Bitmap" X="0" Y="0" Width="370" Height="44" Text="WixUI_Bmp_Banner" TabSkip="yes"/>' +
    '<Control Id="First" Type="Text" X="26" Y="51" Width="318" Height="52" Text="[SvWelcome]  [SvAbout]"><Condition Action="hide">WIX_UPGRADE_DETECTED</Condition></Control>' +
    '<Control Id="Upgrade" Type="Text" X="26" Y="51" Width="318" Height="52" Text="[SvUpgrade]  [SvChanges]"><Condition Action="hide">NOT WIX_UPGRADE_DETECTED</Condition></Control>' +
    '<Control Id="Label" Type="Text" X="26" Y="104" Width="318" Height="16" Text="[SvShortcuts]"/>' +
    controls.join('\n') +
    '<Control Id="Back" Type="PushButton" X="180" Y="243" Width="56" Height="17" Text="!(loc.WixUIBack)"><Publish Event="NewDialog" Value="InstallDirDlg">1</Publish></Control>' +
    '<Control Id="Next" Default="yes" Type="PushButton" X="236" Y="243" Width="56" Height="17" Text="!(loc.WixUINext)"><Publish Event="NewDialog" Value="VerifyReadyDlg">1</Publish></Control>' +
    '<Control Id="Cancel" Cancel="yes" Type="PushButton" X="304" Y="243" Width="56" Height="17" Text="!(loc.WixUICancel)"><Publish Event="SpawnDialog" Value="CancelDlg">1</Publish></Control></Dialog>'
  source = source
    .replace('Value="VerifyReadyDlg" Order="6">WixAppFolder', 'Value="InstallDirDlg" Order="6">WixAppFolder')
    .replace(
      'Dialog="InstallDirDlg" Control="Next" Event="NewDialog" Value="VerifyReadyDlg" Order="2"',
      'Dialog="InstallDirDlg" Control="Next" Event="NewDialog" Value="SvOptionsDlg" Order="9"'
    )
    .replace(
      'Dialog="VerifyReadyDlg" Control="Back" Event="NewDialog" Value="InstallScopeDlg" Order="2"',
      'Dialog="VerifyReadyDlg" Control="Back" Event="NewDialog" Value="SvOptionsDlg" Order="9"'
    )
  return source.replace(
    marker,
    [
      marker,
      ...properties,
      ...actions,
      '<InstallUISequence>' + sequence.join('\n') + '</InstallUISequence>',
      '<UI>' + screen + '</UI>'
    ].join('\n')
  )
}
module.exports = { addOptions }
