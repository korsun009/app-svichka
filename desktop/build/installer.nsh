!macro customUnInstall
  ${ifNot} ${isUpdated}
    IfFileExists "$INSTDIR\${APP_EXECUTABLE_FILENAME}" 0 +2
      ExecWait '"$INSTDIR\${APP_EXECUTABLE_FILENAME}" --switcher-clear-autostart'
  ${endIf}
!macroend
