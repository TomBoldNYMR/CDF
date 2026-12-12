; Car Deal Finder installer (NSIS). Build: makensis -DVERSION=1.2.3 CarDealFinder.nsi
; Installs per-user (no admin prompt) to %LOCALAPPDATA%\Programs\CarDealFinder.
; Silent update mode (used by the app's auto-updater): CarDealFinder-Setup.exe /S [/TRAY]

Unicode true
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"

!ifndef VERSION
  !define VERSION "1.0.0"
!endif
!define APPNAME "Car Deal Finder"
!define EXE "CarDealFinder.exe"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\CarDealFinder"
!define RUNKEY "Software\Microsoft\Windows\CurrentVersion\Run"

Name "${APPNAME}"
OutFile "..\dist\CarDealFinder-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\CarDealFinder"
InstallDirRegKey HKCU "Software\CarDealFinder" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma
BrandingText "${APPNAME} ${VERSION}"

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "FileDescription" "${APPNAME} Setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Car Deal Finder"

!define MUI_ICON "..\src\Resources\icon.ico"
!define MUI_UNICON "..\src\Resources\icon.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "wizard.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "wizard.bmp"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP "header.bmp"
!define MUI_ABORTWARNING
!define MUI_COMPONENTSPAGE_NODESC

!define MUI_WELCOMEPAGE_TITLE "Install ${APPNAME} ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "Car Deal Finder watches Facebook Marketplace for cars that match what you want, flags the good deals, and tells you when new ones appear.$\r$\n$\r$\nIt installs just for you, so no administrator password is needed. Future versions install themselves automatically.$\r$\n$\r$\nClick Next to continue."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "Open Car Deal Finder now"
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Var TrayMode

!macro CloseApp
  ; Ask the running app to stop, then make sure it has.
  nsExec::Exec 'taskkill /IM "${EXE}"'
  Sleep 1500
  nsExec::Exec 'taskkill /F /IM "${EXE}"'
  ; Also close the Edge windows the app started (its hidden checker and its app window),
  ; which keep running if the app itself is force-closed. Only Edge/Chrome processes started
  ; with a Car Deal Finder profile folder are touched - never your normal browser.
  nsExec::Exec `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "Get-CimInstance Win32_Process | Where-Object { ($$_.Name -eq 'msedge.exe' -or $$_.Name -eq 'chrome.exe') -and $$_.CommandLine -like '*\CarDealFinder\*' } | ForEach-Object { Stop-Process -Id $$_.ProcessId -Force -ErrorAction SilentlyContinue }"`
  Sleep 1000
!macroend

Function .onInit
  StrCpy $TrayMode "0"
  ${GetParameters} $R0
  ClearErrors
  ${GetOptions} $R0 "/TRAY" $R1
  ${IfNot} ${Errors}
    StrCpy $TrayMode "1"
  ${EndIf}
  ${If} ${Silent}
    ; Updating: keep the user's choices about shortcuts and startup as they are.
    SectionSetFlags 1 0
    SectionSetFlags 2 0
  ${EndIf}
FunctionEnd

Section "Car Deal Finder (required)" SecMain
  SectionIn RO
  !insertmacro CloseApp
  SetOutPath "$INSTDIR"
  SetOverwrite on
  File "..\${EXE}"
  File "/oname=README.md" "..\README.md"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  CreateDirectory "$SMPROGRAMS\${APPNAME}"
  CreateShortCut "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0
  CreateShortCut "$SMPROGRAMS\${APPNAME}\Uninstall ${APPNAME}.lnk" "$INSTDIR\Uninstall.exe"

  WriteRegStr HKCU "Software\CarDealFinder" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayName" "${APPNAME}"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTKEY}" "Publisher" "Car Deal Finder"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\${EXE}"
  WriteRegStr HKCU "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "${UNINSTKEY}" "EstimatedSize" "$0"

  ; If "Start with Windows" was already on, point it at the installed copy.
  ReadRegStr $0 HKCU "${RUNKEY}" "CarDealFinder"
  ${If} $0 != ""
    WriteRegStr HKCU "${RUNKEY}" "CarDealFinder" '"$INSTDIR\${EXE}" --tray'
  ${EndIf}

  ${If} ${Silent}
    ; Auto-update finished: start the new version again.
    ${If} $TrayMode == "1"
      Exec '"$INSTDIR\${EXE}" --tray'
    ${Else}
      Exec '"$INSTDIR\${EXE}"'
    ${EndIf}
  ${EndIf}
SectionEnd

Section "Desktop shortcut" SecDesktop
  CreateShortCut "$DESKTOP\${APPNAME}.lnk" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0
SectionEnd

Section "Start with Windows (keeps checking in the background)" SecStartup
  WriteRegStr HKCU "${RUNKEY}" "CarDealFinder" '"$INSTDIR\${EXE}" --tray'
SectionEnd

Section "Uninstall"
  !insertmacro CloseApp
  Delete "$INSTDIR\${EXE}"
  Delete "$INSTDIR\README.md"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk"
  Delete "$SMPROGRAMS\${APPNAME}\Uninstall ${APPNAME}.lnk"
  RMDir "$SMPROGRAMS\${APPNAME}"
  Delete "$DESKTOP\${APPNAME}.lnk"
  DeleteRegValue HKCU "${RUNKEY}" "CarDealFinder"
  DeleteRegKey HKCU "${UNINSTKEY}"
  DeleteRegKey HKCU "Software\CarDealFinder"
  ${IfNot} ${Silent}
    MessageBox MB_YESNO|MB_ICONQUESTION "Also delete your saved listings, settings and Facebook login for Car Deal Finder?$\r$\n$\r$\nChoose No to keep them in case you reinstall." /SD IDNO IDNO keep
      RMDir /r "$LOCALAPPDATA\CarDealFinder"
    keep:
  ${EndIf}
SectionEnd
