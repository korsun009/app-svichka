const { copyFileSync } = require('node:fs')

// Keep the bytes embedded in this installer for the release signature and digest checks.
const uninstaller = process.argv[2]
copyFileSync(uninstaller, uninstaller + '.verify.exe')
