!ifndef BUILD_UNINSTALLER
!include nsDialogs.nsh
!ifdef UNINSTALLER_OUT_FILE
; Record the final bytes before electron-builder embeds and removes the uninstaller.
!system 'node "${BUILD_RESOURCES_DIR}\preserve-uninstaller.cjs" "${UNINSTALLER_OUT_FILE}"' = 0
!endif
Var SvDesktopBox
Var SvMenuBox
Var SvDesktopChoice
Var SvMenuChoice
Var SvWelcomeTitle
Var SvWelcomeText

!tempfile svLanguageFile
!system 'node "${BUILD_RESOURCES_DIR}\installer-locales.cjs" "${svLanguageFile}"' = 0
!include "${svLanguageFile}"
!delfile "${svLanguageFile}"

!macro customWelcomePage
Function SvPrepareWelcome
  ReadRegStr $0 HKCU "${INSTALL_REGISTRY_KEY}" InstallLocation
  ReadRegStr $1 HKLM "${INSTALL_REGISTRY_KEY}" InstallLocation
  ${If} $0 != ""
  ${OrIf} $1 != ""
    StrCpy $SvWelcomeTitle "$(SvUpdate) ${VERSION}"
    StrCpy $SvWelcomeText "$(SvChanges)"
  ${Else}
    StrCpy $SvWelcomeTitle "$(SvFirst)"
    StrCpy $SvWelcomeText "$(SvAbout)"
  ${EndIf}
FunctionEnd

  !define MUI_PAGE_CUSTOMFUNCTION_PRE SvPrepareWelcome
  !define MUI_WELCOMEPAGE_TITLE "$SvWelcomeTitle"
  !define MUI_WELCOMEPAGE_TEXT "$SvWelcomeText"
  !insertmacro MUI_PAGE_WELCOME
!macroend

!macro customInstall
  ${If} $SvDesktopChoice == "0"
    Delete "$newDesktopLink"
  ${EndIf}
  ${If} $SvMenuChoice == "0"
    Delete "$newStartMenuLink"
    StrCpy $launchLink "$appExe"
  ${EndIf}
!macroend
!endif

!macro customPageAfterChangeDir
Function SvOptions
  ${If} ${isUpdated}
    Abort
  ${EndIf}
  !insertmacro MUI_HEADER_TEXT "$(SvOptions)" "Svichka ${VERSION}"
  nsDialogs::Create 1018
  Pop $0
  ${If} $0 == error
    Abort
  ${EndIf}
  ${NSD_CreateCheckbox} 6u 15u 95% 16u "$(SvDesktop)"
  Pop $SvDesktopBox
  ${NSD_CreateCheckbox} 6u 42u 95% 16u "$(SvStart)"
  Pop $SvMenuBox
  ${If} $SvDesktopChoice != "0"
    ${NSD_Check} $SvDesktopBox
  ${EndIf}
  ${If} $SvMenuChoice != "0"
    ${NSD_Check} $SvMenuBox
  ${EndIf}
  nsDialogs::Show
FunctionEnd
Function SvOptionsLeave
  ${NSD_GetState} $SvDesktopBox $SvDesktopChoice
  ${NSD_GetState} $SvMenuBox $SvMenuChoice
FunctionEnd
  Page custom SvOptions SvOptionsLeave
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
