; Sift installer (NSIS 3).
;
; Build the folder version of the app first, then compile this script:
;   set SIFT_MODE=onedir
;   pyinstaller sift.spec --noconfirm --distpath dist\app
;   makensis installer\sift.nsi
;
; Installs per user (no admin prompt) into %LOCALAPPDATA%\Programs\Sift,
; like VS Code's user installer. Everything goes under HKCU.

; Sift is 64-bit only, so the installer is too when this NSIS has 64-bit stubs.
; The standard NSIS download (and CI's) only ships 32-bit stubs; a 32-bit
; installer works the same here since everything goes to per-user locations
; (HKCU, %LOCALAPPDATA%) that Windows doesn't redirect for 32-bit programs.
!if /FileExists "${NSISDIR}\Stubs\zlib-amd64-unicode"
  Target amd64-unicode
!else
  Target x86-unicode
!endif
ManifestDPIAware true
SetCompressor /SOLID lzma

!define APP_NAME     "Sift"
!define APP_EXE      "Sift.exe"
!ifndef VERSION
  !define VERSION    "1.3.0"
!endif
!define PUBLISHER    "Sift"
!define UNINST_KEY   "Software\Microsoft\Windows\CurrentVersion\Uninstall\Sift"
!define INSTALL_KEY  "Software\Sift\Install"
!define MENU_LABEL   "Search with Sift"

!ifndef SOURCE_DIR
  !define SOURCE_DIR "..\dist\app\Sift"
!endif
!ifndef OUT_FILE
  !define OUT_FILE   "..\dist\Sift-Setup-${VERSION}.exe"
!endif

Name "${APP_NAME}"
OutFile "${OUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\Sift"
InstallDirRegKey HKCU "${INSTALL_KEY}" "Path"
RequestExecutionLevel user
BrandingText " "

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APP_NAME}"
VIAddVersionKey "FileDescription" "${APP_NAME} installer"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "CompanyName" "${PUBLISHER}"
VIAddVersionKey "LegalCopyright" " "

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "Sections.nsh"

; ---------------------------------------------------------------------------
; Look
; ---------------------------------------------------------------------------

!define MUI_ICON   "..\assets\sift.ico"
!define MUI_UNICON "..\assets\sift.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP   "wizard.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "wizard.bmp"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP   "header.bmp"
!define MUI_HEADERIMAGE_UNBITMAP "header.bmp"
!define MUI_ABORTWARNING

!define MUI_WELCOMEPAGE_TITLE "Install Sift ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "Sift searches source and text files for a string and previews every match.$\r$\n$\r$\nThis installs Sift for your Windows account only, so you won't need administrator rights.$\r$\n$\r$\nClick Next to continue."

!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "Start Sift"
!define MUI_FINISHPAGE_TEXT "Sift is installed.$\r$\n$\r$\nRight-click any folder in File Explorer and choose $\"${MENU_LABEL}$\" to search it. On Windows 11 the option is under $\"Show more options$\"."

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_COMPONENTS
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

; ---------------------------------------------------------------------------
; Running instances
; ---------------------------------------------------------------------------

!macro CLOSE_RUNNING UN
Function ${UN}CloseRunning
  ; tasklist | find exits 0 when Sift.exe is running (search workers count too).
  nsExec::ExecToStack 'cmd /c tasklist /FI "IMAGENAME eq ${APP_EXE}" /NH | find /I "${APP_EXE}"'
  Pop $0
  Pop $1
  ${If} $0 == 0
    MessageBox MB_OKCANCEL|MB_ICONINFORMATION "Sift is running.$\r$\n$\r$\nClick OK to close it and continue." /SD IDOK IDOK close
    Abort
    close:
    nsExec::Exec 'taskkill /IM ${APP_EXE} /T /F'
    Pop $0
    Sleep 1000
  ${EndIf}
FunctionEnd
!macroend
!insertmacro CLOSE_RUNNING ""
!insertmacro CLOSE_RUNNING "un."

Function un.onInit
  Call un.CloseRunning
FunctionEnd

; ---------------------------------------------------------------------------
; Sections
; ---------------------------------------------------------------------------

Section "Sift" SecCore
  SectionIn RO
  SetOutPath "$INSTDIR"
  ; The app folder's contents change between versions; clear the old runtime.
  RMDir /r "$INSTDIR\_internal"
  File /r "${SOURCE_DIR}\*.*"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  WriteRegStr HKCU "${INSTALL_KEY}" "Path" "$INSTDIR"

  WriteRegStr   HKCU "${UNINST_KEY}" "DisplayName"     "${APP_NAME}"
  WriteRegStr   HKCU "${UNINST_KEY}" "DisplayVersion"  "${VERSION}"
  WriteRegStr   HKCU "${UNINST_KEY}" "Publisher"       "${PUBLISHER}"
  WriteRegStr   HKCU "${UNINST_KEY}" "DisplayIcon"     "$INSTDIR\${APP_EXE},0"
  WriteRegStr   HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr   HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr   HKCU "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "${UNINST_KEY}" "EstimatedSize" "$0"
SectionEnd

Section "Explorer context menu" SecContext
  ; Right-click a folder
  WriteRegStr HKCU "Software\Classes\Directory\shell\Sift"                    "" "${MENU_LABEL}"
  WriteRegStr HKCU "Software\Classes\Directory\shell\Sift"                    "Icon" '"$INSTDIR\${APP_EXE}",0'
  WriteRegStr HKCU "Software\Classes\Directory\shell\Sift\command"            "" '"$INSTDIR\${APP_EXE}" "%1"'
  ; Right-click empty space inside an open folder
  WriteRegStr HKCU "Software\Classes\Directory\Background\shell\Sift"         "" "${MENU_LABEL}"
  WriteRegStr HKCU "Software\Classes\Directory\Background\shell\Sift"         "Icon" '"$INSTDIR\${APP_EXE}",0'
  WriteRegStr HKCU "Software\Classes\Directory\Background\shell\Sift\command" "" '"$INSTDIR\${APP_EXE}" "%V"'
  ; Right-click a drive
  WriteRegStr HKCU "Software\Classes\Drive\shell\Sift"                        "" "${MENU_LABEL}"
  WriteRegStr HKCU "Software\Classes\Drive\shell\Sift"                        "Icon" '"$INSTDIR\${APP_EXE}",0'
  WriteRegStr HKCU "Software\Classes\Drive\shell\Sift\command"                "" '"$INSTDIR\${APP_EXE}" "%1"'
SectionEnd

Section "Start menu shortcut" SecStart
  CreateShortcut "$SMPROGRAMS\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
SectionEnd

Section /o "Desktop shortcut" SecDesktop
  CreateShortcut "$DESKTOP\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
SectionEnd

; Runs last: removes what was unticked when reinstalling over an older install,
; and remembers the choices for the next upgrade.
Section "-Finish"
  ${IfNot} ${SectionIsSelected} ${SecContext}
    DeleteRegKey HKCU "Software\Classes\Directory\shell\Sift"
    DeleteRegKey HKCU "Software\Classes\Directory\Background\shell\Sift"
    DeleteRegKey HKCU "Software\Classes\Drive\shell\Sift"
    WriteRegDWORD HKCU "${INSTALL_KEY}" "ContextMenu" 0
  ${Else}
    WriteRegDWORD HKCU "${INSTALL_KEY}" "ContextMenu" 1
  ${EndIf}
  ${IfNot} ${SectionIsSelected} ${SecStart}
    Delete "$SMPROGRAMS\${APP_NAME}.lnk"
  ${EndIf}
  ${IfNot} ${SectionIsSelected} ${SecDesktop}
    Delete "$DESKTOP\${APP_NAME}.lnk"
    WriteRegDWORD HKCU "${INSTALL_KEY}" "DesktopShortcut" 0
  ${Else}
    WriteRegDWORD HKCU "${INSTALL_KEY}" "DesktopShortcut" 1
  ${EndIf}
  ; Tell Explorer that file associations / verbs changed.
  System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'
SectionEnd

Function .onInit
  Call CloseRunning
  ; On upgrade, preselect the context-menu and desktop choices made last time.
  ReadRegDWORD $0 HKCU "${INSTALL_KEY}" "ContextMenu"
  ${If} $0 == "0"
    !insertmacro UnselectSection ${SecContext}
  ${EndIf}
  ReadRegDWORD $0 HKCU "${INSTALL_KEY}" "DesktopShortcut"
  ${If} $0 == "1"
    !insertmacro SelectSection ${SecDesktop}
  ${EndIf}
FunctionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SecCore}    "The Sift application."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecContext} "Adds $\"${MENU_LABEL}$\" when you right-click a folder, a drive, or the background of an open folder."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecStart}   "Adds Sift to the Start menu."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecDesktop} "Puts a Sift shortcut on the desktop."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

; ---------------------------------------------------------------------------
; Uninstall
; ---------------------------------------------------------------------------

Section "un.Sift" UnSecCore
  SectionIn RO
  DeleteRegKey HKCU "Software\Classes\Directory\shell\Sift"
  DeleteRegKey HKCU "Software\Classes\Directory\Background\shell\Sift"
  DeleteRegKey HKCU "Software\Classes\Drive\shell\Sift"
  System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'

  Delete "$SMPROGRAMS\${APP_NAME}.lnk"
  Delete "$DESKTOP\${APP_NAME}.lnk"

  ; Only remove what we installed. Never RMDir /r $INSTDIR: it may be a folder
  ; the user picked that holds other things.
  RMDir /r "$INSTDIR\_internal"
  Delete "$INSTDIR\${APP_EXE}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"

  DeleteRegKey HKCU "${UNINST_KEY}"
  DeleteRegKey HKCU "${INSTALL_KEY}"
  DeleteRegKey /ifempty HKCU "Software\Sift"
SectionEnd

Section /o "un.Remove my settings" UnSecSettings
  ; Saved folder, filters, window layout, chosen editor (QSettings) and the file cache.
  DeleteRegKey HKCU "Software\Sift\Sift"
  RMDir /r "$LOCALAPPDATA\Sift\Cache"
  RMDir "$LOCALAPPDATA\Sift"
  DeleteRegKey /ifempty HKCU "Software\Sift"
SectionEnd

!insertmacro MUI_UNFUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${UnSecCore}     "Removes Sift, its shortcuts and the Explorer context menu."
  !insertmacro MUI_DESCRIPTION_TEXT ${UnSecSettings} "Also deletes the saved folder, filters, window layout, editor choice and the file cache."
!insertmacro MUI_UNFUNCTION_DESCRIPTION_END
