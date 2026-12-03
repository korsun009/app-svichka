const { languages, translations } = require('./installer-locales.cjs')

const escapeXml = value => value.replaceAll('&', '&amp;').replaceAll('"', '&quot;').replaceAll('<', '&lt;').replaceAll('>', '&gt;')

// WiX owns the dialogs and their navigation. Override its localization references
// with formatted MSI properties, so one signed MSI serves all three languages.
const standard = {
  title: 'BrowseDlg_Title CancelDlg_Title ExitDialog_Title FatalError_Title FilesInUse_Title InstallDirDlg_Title InstallScopeDlg_Title InvalidDirDlg_Title MaintenanceTypeDlg_Title MaintenanceWelcomeDlg_Title MsiRMFilesInUse_Title OutOfDiskDlg_Title OutOfRbDiskDlg_Title PrepareDlg_Title ProgressDlg_Title ResumeDlg_Title UserExit_Title VerifyReadyDlg_Title WelcomeDlg_Title',
  back: 'WixUIBack', next: 'WixUINext', cancel: 'WixUICancel', finish: 'WixUIFinish',
  yes: 'WixUIYes', no: 'WixUINo', retry: 'WixUIRetry', ignore: 'WixUIIgnore', ok: 'WixUIOK', print: 'WixUIPrint',
  scopeTitle: 'InstallScopeDlgTitle', scopeDescription: 'InstallScopeDlgDescription',
  scopeCurrent: 'InstallScopeDlgPerUser', scopeCurrentHelp: 'InstallScopeDlgPerUserDescription',
  scopeUnavailable: 'InstallScopeDlgNoPerUserDescription', scopeEveryone: 'InstallScopeDlgPerMachine',
  scopeEveryoneHelp: 'InstallScopeDlgPerMachineDescription',
  folder: 'InstallDirDlgFolderLabel InstallScopeDlgFolderLabel', folderTitle: 'InstallDirDlgTitle',
  folderDescription: 'InstallDirDlgDescription', changeFolder: 'InstallDirDlgChange InstallScopeDlgChange',
  browseTitle: 'BrowseDlgTitle', browseHelp: 'BrowseDlgDescription', lookIn: 'BrowseDlgComboLabel', folderName: 'BrowseDlgPathLabel',

  cancelPrompt: 'CancelDlgText', prepare: 'PrepareDlgTitle', prepareHelp: 'PrepareDlgDescription',
  install: 'VerifyReadyDlgInstall', change: 'VerifyReadyDlgChange MaintenanceTypeDlgChangeButton',
  repair: 'VerifyReadyDlgRepair MaintenanceTypeDlgRepairButton', remove: 'VerifyReadyDlgRemove MaintenanceTypeDlgRemoveButton',
  update: 'VerifyReadyDlgUpdate', readyInstall: 'VerifyReadyDlgInstallTitle', readyChange: 'VerifyReadyDlgChangeTitle',
  readyRepair: 'VerifyReadyDlgRepairTitle', readyRemove: 'VerifyReadyDlgRemoveTitle', readyUpdate: 'VerifyReadyDlgUpdateTitle',
  confirmInstall: 'VerifyReadyDlgInstallText', confirmChange: 'VerifyReadyDlgChangeText', confirmRepair: 'VerifyReadyDlgRepairText',
  confirmRemove: 'VerifyReadyDlgRemoveText', confirmUpdate: 'VerifyReadyDlgUpdateText',
  installing: 'ProgressDlgTitleInstalling', updating: 'ProgressDlgTitleUpdating', changing: 'ProgressDlgTitleChanging',
  repairing: 'ProgressDlgTitleRepairing', removing: 'ProgressDlgTitleRemoving',
  working: 'ProgressDlgTextInstalling ProgressDlgTextUpdating ProgressDlgTextChanging ProgressDlgTextRepairing ProgressDlgTextRemoving',
  progress: 'ProgressDlgProgressBar ProgressDlgStatusLabel', done: 'ExitDialogTitle',
  doneHelp: 'ExitDialogDescription FatalErrorDescription2 UserExitDescription2',
  maintenance: 'MaintenanceTypeDlgTitle MaintenanceWelcomeDlgTitle', maintenanceHelp: 'MaintenanceTypeDlgDescription MaintenanceWelcomeDlgDescription',
  changeHelp: 'MaintenanceTypeDlgChangeText', removeHelp: 'MaintenanceTypeDlgRemoveText', repairHelp: 'MaintenanceTypeDlgRepairText',
  unavailable: 'MaintenanceTypeDlgChangeDisabledText MaintenanceTypeDlgRemoveDisabledText MaintenanceTypeDlgRepairDisabledText',
  failed: 'FatalErrorTitle', failedHelp: 'FatalErrorDescription1', interrupted: 'UserExitTitle', interruptedHelp: 'UserExitDescription1'
}
const big = /^(PrepareDlgTitle|WelcomeDlgTitle|ExitDialogTitle|MaintenanceWelcomeDlgTitle|FatalErrorTitle|UserExitTitle)$/
function style(id) {
  if (big.test(id)) return '{\\WixUI_Font_Bigger}'
  if (id === 'InstallScopeDlgPerUser' || id === 'InstallScopeDlgPerMachine') return '{\\WixUI_Font_Title}'
  if (!id.endsWith('_Title') && (id.endsWith('Title') || id.startsWith('ProgressDlgTitle'))) return '{\\WixUI_Font_Title}'
  return ''
}

const prop = key => 'SvUi' + key[0].toUpperCase() + key.slice(1)
const selection = {
  SvUiWelcomeTitle: ['SvWelcome', 'SvUpgrade'], SvUiWelcomeBody: ['SvAbout', 'SvChanges'],
  SvUiActionCaption: [prop('install'), prop('update')], SvUiReadyCaption: [prop('readyInstall'), prop('readyUpdate')],
  SvUiConfirmBody: [prop('confirmInstall'), prop('confirmUpdate')], SvUiProgressCaption: [prop('installing'), prop('updating')]
}
const selected = new Map(Object.entries(selection).map(([name, [first]]) => [first, name]))
function dialogResources() {
  const wxl = []
  function reference(id, property) {
    wxl.push('<String Id="' + id + '">' + style(id) + '[' + property + ']</String>')
  }
  for (const [key, references] of Object.entries(standard)) {
    for (const id of references.split(' ')) reference(id, selected.get(prop(key)) || prop(key))
  }
  reference('WelcomeDlgTitle', 'SvUiWelcomeTitle')
  reference('WelcomeDlgDescription', 'SvUiWelcomeBody')
  return '<WixLocalization xmlns="http://wixtoolset.org/schemas/v4/wxl" Culture="en-us" Codepage="65001">\n' +
    '<String Id="CancelDlgIconTooltip">ⓘ</String>\n' +
    // Windows Installer publishes engine diagnostics here verbatim, including
    // unexpanded English placeholders. The localized progress bar remains live.
    '<UI Dialog="ProgressDlg" Control="ActionText" Width="0" Height="0"/>\n' +
    '<UI Dialog="ProgressDlg" Control="StatusLabel" Width="320"/>\n' + wxl.join('\n') + '\n</WixLocalization>'
}

function addDialogTranslations(source) {
  const properties = []
  const actions = []
  const sequence = []
  function assign(id, property, value, anchor, condition) {
    actions.push('<CustomAction Id="' + id + '" Property="' + property + '" Value="' + escapeXml(value) + '"/>')
    sequence.push('<Custom Action="' + id + '" Before="' + anchor + '">' + condition + '</Custom>')
  }
  // PrepareDlg appears before normal costing begins. Its own controls and
  // window caption must already have the session language at that point.
  const early = new Set(['title', 'cancel', 'prepare', 'prepareHelp'])
  for (const key of [...Object.keys(standard), 'up', 'newFolder', 'downgrade']) {
    const property = prop(key)
    const fallback = translations('en').msi[key]
    if (!fallback.includes('[')) properties.push('<Property Id="' + property + '" Value="' + escapeXml(fallback) + '"/>')
    const anchor = early.has(key) || key === 'downgrade' ? 'PrepareDlg' : 'ValidateProductID'
    const englishCondition = 'UserLanguageID &lt;&gt; 1049 AND UserLanguageID &lt;&gt; 2052'
    for (const lang of ['en', 'ru', 'zh']) {
      const value = translations(lang).msi[key]
      if (!value) throw new Error('Missing MSI translation ' + lang + '.' + key)
      if (lang === 'en' && !value.includes('[')) continue
      assign(property + lang, property, value, anchor, lang === 'en' ? englishCondition : 'UserLanguageID = ' + languages[lang])
    }
  }
  // At this point FindRelatedProducts has discovered an existing installation
  // and all localized property values are available, including formatted names.
  for (const [target, [first, upgrade]] of Object.entries(selection)) {
    assign(target + 'First', target, '[' + first + ']', 'CostFinalize', 'NOT WIX_UPGRADE_DETECTED')
    assign(target + 'Upgrade', target, '[' + upgrade + ']', 'CostFinalize', 'WIX_UPGRADE_DETECTED')
  }
  // MSI's Help column does not expand session properties. Use accessible text
  // buttons in the native directory picker; they keep the standard MSI events.
  const browse = `<UI><Dialog Id="SvBrowseDlg" Width="370" Height="270" Title="[SvUiTitle]">
    <Control Id="PathEdit" Type="PathEdit" X="25" Y="202" Width="320" Height="18" Property="_BrowseProperty" Indirect="yes"/>
    <Control Id="OK" Type="PushButton" X="240" Y="243" Width="56" Height="17" Default="yes" Text="[SvUiOk]">
      <Publish Event="SetTargetPath" Value="[_BrowseProperty]" Order="1">1</Publish>
      <Publish Event="DoAction" Value="WixUIValidatePath" Order="2">NOT WIXUI_DONTVALIDATEPATH</Publish>
      <Publish Event="SpawnDialog" Value="InvalidDirDlg" Order="3">NOT WIXUI_DONTVALIDATEPATH AND WIXUI_INSTALLDIR_VALID &lt;&gt; "1"</Publish>
      <Publish Event="EndDialog" Value="Return" Order="4">WIXUI_DONTVALIDATEPATH OR WIXUI_INSTALLDIR_VALID = "1"</Publish></Control>
    <Control Id="Cancel" Type="PushButton" X="304" Y="243" Width="56" Height="17" Cancel="yes" Text="[SvUiCancel]">
      <Publish Event="Reset" Value="0" Order="1">1</Publish><Publish Event="EndDialog" Value="Return" Order="2">1</Publish></Control>
    <Control Id="LookIn" Type="Text" X="25" Y="58" Width="58" Height="12" Text="[SvUiLookIn]"/>
    <Control Id="DirectoryCombo" Type="DirectoryCombo" X="86" Y="55" Width="259" Height="80" Property="_BrowseProperty" Indirect="yes" Fixed="yes" Remote="yes"/>
    <Control Id="Up" Type="PushButton" X="25" Y="78" Width="100" Height="17" Text="[SvUiUp]"><Publish Event="DirectoryListUp" Value="0">1</Publish></Control>
    <Control Id="NewFolder" Type="PushButton" X="129" Y="78" Width="120" Height="17" Text="[SvUiNewFolder]"><Publish Event="DirectoryListNew" Value="0">1</Publish></Control>
    <Control Id="DirectoryList" Type="DirectoryList" X="25" Y="100" Width="320" Height="83" Property="_BrowseProperty" Indirect="yes" Sunken="yes"/>
    <Control Id="PathLabel" Type="Text" X="25" Y="190" Width="320" Height="10" Text="[SvUiFolderName]"/>
    <Control Id="Banner" Type="Bitmap" X="0" Y="0" Width="370" Height="44" Text="WixUI_Bmp_Banner" TabSkip="yes"/>
    <Control Id="Line" Type="Line" X="0" Y="44" Width="370" Height="0"/><Control Id="BottomLine" Type="Line" X="0" Y="234" Width="370" Height="0"/>
    <Control Id="Description" Type="Text" X="25" Y="23" Width="275" Height="15" Transparent="yes" NoPrefix="yes" Text="[SvUiBrowseHelp]"/>
    <Control Id="Title" Type="Text" X="15" Y="6" Width="275" Height="15" Transparent="yes" NoPrefix="yes" Text="{\\WixUI_Font_Title}[SvUiBrowseTitle]"/>
    </Dialog><Publish Dialog="InstallDirDlg" Control="ChangeFolder" Event="SpawnDialog" Value="SvBrowseDlg" Order="3">1</Publish></UI>`
  const end = '  </Product>'
  if (!source.includes(end)) throw new Error('Missing WiX Product element.')
  return source.replace(/DowngradeErrorMessage='[^']*'/, 'DowngradeErrorMessage="[SvUiDowngrade]"').replace(end,
    [browse, ...properties, ...actions, '<InstallUISequence>' + sequence.join('\n') + '</InstallUISequence>', end].join('\n'))
}

module.exports = { addDialogTranslations, dialogResources }
