!macro customPageAfterChangeDir
  !ifdef allowToChangeInstallationDirectory
    ; Keep the registered directory on upgrade, including custom directories.
    ; Apply the builder's directory safety checks for all new destinations.
    !undef MUI_PAGE_CUSTOMFUNCTION_PRE
    !define MUI_PAGE_CUSTOMFUNCTION_PRE SvichkaInstallFilesPre
    Function SvichkaInstallFilesPre
      ReadRegStr $0 SHELL_CONTEXT "${INSTALL_REGISTRY_KEY}" InstallLocation
      ${If} $0 != ""
      ${AndIf} $0 == $INSTDIR
        Return
      ${EndIf}
      Call instFilesPre
    FunctionEnd
  !endif
!macroend

!macro customUnInstall
  ${ifNot} ${isUpdated}
    IfFileExists "$INSTDIR\${APP_EXECUTABLE_FILENAME}" 0 +2
      ExecWait '"$INSTDIR\${APP_EXECUTABLE_FILENAME}" --switcher-clear-autostart'
  ${endIf}
!macroend
