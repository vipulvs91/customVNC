; Builds customVNC-<version>-windows-x64-setup.exe. It installs for the current user, so it needs no
; administrator rights. Run through packaging/windows/build.sh.
Unicode true
SetCompressor /SOLID lzma
Name "customVNC"
OutFile "${OUT}"
InstallDir "$LOCALAPPDATA\Programs\customVNC"
RequestExecutionLevel user
Icon "${ROOT}/assets/icon.ico"
UninstallIcon "${ROOT}/assets/icon.ico"
!define UNINSTALL "Software\Microsoft\Windows\CurrentVersion\Uninstall\customVNC"

!include MUI2.nsh
!define MUI_ICON "${ROOT}/assets/icon.ico"
!define MUI_UNICON "${ROOT}/assets/icon.ico"
!define MUI_FINISHPAGE_RUN "$INSTDIR\customVNC.exe"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

; Fails if the app is running, because Windows then locks its files.
!macro CheckClosed
  IfFileExists "$INSTDIR\customVNC.exe" 0 +7
  ClearErrors
  FileOpen $0 "$INSTDIR\customVNC.exe" a
  IfErrors 0 +3
  MessageBox MB_OK|MB_ICONEXCLAMATION "Close customVNC first, then try again." /SD IDOK
  Abort
  FileClose $0
!macroend

Section
  !insertmacro CheckClosed
  SetOutPath "$INSTDIR"
  File "${APP}/*"
  CreateShortcut "$SMPROGRAMS\customVNC.lnk" "$INSTDIR\customVNC.exe"
  WriteUninstaller "$INSTDIR\uninstall.exe"
  WriteRegStr HKCU "${UNINSTALL}" "DisplayName" "customVNC"
  WriteRegStr HKCU "${UNINSTALL}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTALL}" "DisplayIcon" "$INSTDIR\customVNC.exe"
  WriteRegStr HKCU "${UNINSTALL}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegDWORD HKCU "${UNINSTALL}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  !insertmacro CheckClosed
  ; Only files this installer put there.
  !include "${DELETELIST}"
  Delete "$INSTDIR\uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\customVNC.lnk"
  DeleteRegKey HKCU "${UNINSTALL}"
SectionEnd
