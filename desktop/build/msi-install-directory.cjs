const { execFileSync } = require('node:child_process')
const { mkdirSync } = require('node:fs')
const path = require('node:path')

function buildDirectoryAction(projectDir, source) {
  const vswhere = path.join(process.env['ProgramFiles(x86)'] || process.env.ProgramFiles, 'Microsoft Visual Studio/Installer/vswhere.exe')
  const msbuild = execFileSync(vswhere, ['-latest', '-products', '*', '-requires', 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64',
    '-find', 'MSBuild\\Current\\Bin\\MSBuild.exe'], { encoding: 'utf8', windowsHide: true }).trim()
  if (!msbuild) throw new Error('The MSI requires Visual Studio C++ Build Tools and a Windows SDK.')
  const dir = path.join(projectDir, 'directory-action')
  mkdirSync(dir, { recursive: true })
  const arch = source.includes('<Directory Id="ProgramFiles64Folder"') ? 'x64' : 'Win32'
  execFileSync(msbuild, [path.join(__dirname, 'msi-install-directory.vcxproj'), '/nologo', '/verbosity:quiet',
    '/p:Configuration=Release', '/p:Platform=' + arch, '/p:OutDir=' + dir + '/', '/p:IntDir=' + dir + '/obj/'],
    { stdio: 'inherit', windowsHide: true })
  return path.join(dir, 'msi-install-directory.dll')
}

function addDirectoryAction(source, dll) {
  const root = '  </Product>'
  // The MSI engine appends product codes on repeated FindRelatedProducts calls.
  // Clear both old lists when switching scope, then ask MSI to find that scope.
  const scope = /(<Publish Dialog="InstallScopeDlg" Control="Next" Event="(?:NewDialog|DoAction)" Value="(?:InstallDirDlg|FindRelatedProducts)" Order=")([567])(">)/g
  let replaced = 0
  const expanded = source.replace(scope, (_, a, order, b) => {
    replaced++
    return a + ({ 5: 7, 6: 9, 7: 10 })[order] + b
  })
  if (replaced !== 3) throw new Error('The MSI scope dialog changed. Verify the directory selection order.')
  const markup = [
    '<Binary Id="SvDirectoryAction" SourceFile="' + dll.replaceAll('&', '&amp;').replaceAll('"', '&quot;') + '"/>',
    '<CustomAction Id="SvRestoreDirectory" BinaryKey="SvDirectoryAction" DllEntry="RestoreInstallDirectory" Return="check"/>',
    '<CustomAction Id="SvRememberExplicitDir" Property="SvRequestedDirectory" Value="[APPLICATIONFOLDER]"/>',
    '<InstallUISequence><Custom Action="SvRememberExplicitDir" Before="CostInitialize">APPLICATIONFOLDER</Custom></InstallUISequence>',
    '<UI><Publish Dialog="InstallScopeDlg" Control="Next" Property="WIX_UPGRADE_DETECTED" Value="{}" Order="5">1</Publish>',
    '<Publish Dialog="InstallScopeDlg" Control="Next" Property="WIX_DOWNGRADE_DETECTED" Value="{}" Order="6">1</Publish>',
    '<Publish Dialog="InstallScopeDlg" Control="Next" Event="DoAction" Value="SvRestoreDirectory" Order="8">1</Publish></UI>'
  ]
  return expanded.replace(root, markup.join('\n') + '\n' + root)
}

module.exports = { buildDirectoryAction, addDirectoryAction }
