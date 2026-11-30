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
  await writeFile(projectPath, addAutostartCleanup(source), 'utf8')
}

module.exports.addAutostartCleanup = addAutostartCleanup
