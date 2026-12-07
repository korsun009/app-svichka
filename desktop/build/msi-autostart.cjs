const { buildDirectoryAction, addDirectoryAction } = require('./msi-install-directory.cjs')
const { addDialogTranslations, dialogResources } = require('./msi-dialogs.cjs')
const { readFile, writeFile } = require('node:fs/promises')

function addAutostartCleanup(xml) {
  const productEnd = '  </Product>'
  if (xml.split(productEnd).length !== 2 || !/<File\s[^>]*\bId="mainExecutable"/.test(xml)) {
    throw new Error('Windows installer format changed; verify autostart cleanup.')
  }
  const action = `    <Property Id="SWITCHERUPDATEROLLBACK" Secure="yes"/>
    <CustomAction Id="SwitcherClearAutostart" FileKey="mainExecutable" ExeCommand="--switcher-clear-autostart"
      Execute="immediate" Impersonate="yes" Return="ignore"/>`
  const sequenceEnd = '</InstallExecuteSequence>'
  const instruction = '  <Custom Action="SwitcherClearAutostart" Before="RemoveFiles">REMOVE = "ALL" AND NOT UPGRADINGPRODUCTCODE AND NOT SWITCHERUPDATEROLLBACK</Custom>'
  if (xml.includes(sequenceEnd)) {
    return xml.replace(sequenceEnd, instruction + '\n    ' + sequenceEnd).replace(productEnd, action + '\n' + productEnd)
  }
  return xml.replace(productEnd, action + '\n    <InstallExecuteSequence>\n    ' + instruction + '\n    ' + sequenceEnd + '\n' + productEnd)
}

module.exports = async function msiProjectCreated(projectPath) {
  const source = await readFile(projectPath, 'utf8')
  const path = require('node:path')
  // light runs in the generated project directory. Keep the localized strings in Unicode.
  await writeFile(path.join(path.dirname(projectPath), 'svichka-installer.wxl'),
    dialogResources(), 'utf8')
  const escapedPath = name => require('node:path').join(__dirname, name).replaceAll('&', '&amp;').replaceAll('"', '&quot;')
  const artwork = `<WixVariable Id="WixUIBannerBmp" Value="${escapedPath('msiBanner.bmp')}"/>
    <WixVariable Id="WixUIDialogBmp" Value="${escapedPath('msiDialog.bmp')}"/>`
  const withPages = addDialogTranslations(require('./msi-options.cjs').addOptions(addAutostartCleanup(source)))
  const withDirectory = addDirectoryAction(withPages, buildDirectoryAction(path.dirname(projectPath), source))
  await writeFile(projectPath, withDirectory.replace('  </Product>', artwork + '\n  </Product>'), 'utf8')
}

module.exports.addAutostartCleanup = addAutostartCleanup
