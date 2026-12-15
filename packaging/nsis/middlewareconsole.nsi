; MiddlewareConsole installer (per-user, no admin required)
; Invoked by scripts\build-all.ps1 with -D defines: VERSION / VI_VERSION / SOURCE_DIR / OUTFILE / BUNDLED(optional) / ICON_FILE(optional)

Unicode true

!include "MUI2.nsh"
!include "LogicLib.nsh"

!ifndef VERSION
  !define VERSION "1.0.0"
!endif
!ifndef VI_VERSION
  !define VI_VERSION "1.0.0.0"
!endif
!ifndef SOURCE_DIR
  !error "SOURCE_DIR not defined"
!endif
!ifndef OUTFILE
  !define OUTFILE "MiddlewareConsole-setup.exe"
!endif

Name "MiddlewareConsole"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\MiddlewareConsole"
InstallDirRegKey HKCU "Software\MiddlewareConsole" "InstallDir"
RequestExecutionLevel user
ShowInstDetails show
ShowUninstDetails show

; Already-compressed bundled zips: zlib is faster. Plain program files: lzma is smaller.
!ifdef BUNDLED
  SetCompressor /SOLID zlib
!else
  SetCompressor /SOLID lzma
!endif

VIProductVersion "${VI_VERSION}"
VIAddVersionKey "ProductName" "MiddlewareConsole"
VIAddVersionKey "FileDescription" "MiddlewareConsole Installer"
VIAddVersionKey "FileVersion" "${VI_VERSION}"
VIAddVersionKey "ProductVersion" "${VI_VERSION}"
VIAddVersionKey "CompanyName" "MiddlewareConsole"
VIAddVersionKey "LegalCopyright" "Copyright (C) MiddlewareConsole"

!define MUI_ABORTWARNING
!ifdef ICON_FILE
  !define MUI_ICON "${ICON_FILE}"
  !define MUI_UNICON "${ICON_FILE}"
!endif
!define MUI_FINISHPAGE_RUN "$INSTDIR\MiddlewareConsole.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Run MiddlewareConsole"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "SimpChinese"

Section "Install MiddlewareConsole" SecMain

  SetOutPath "$INSTDIR"
  File "${SOURCE_DIR}\MiddlewareConsole.exe"
  SetOutPath "$INSTDIR\app"
  File "${SOURCE_DIR}\app\catalog.json"

!ifdef BUNDLED
  SetOutPath "$INSTDIR\_downloads"
  File /r "${SOURCE_DIR}\_downloads\*"
!endif

  ; Shortcuts (no admin: Start Menu and Desktop are per-user)
  CreateDirectory "$SMPROGRAMS\MiddlewareConsole"
  CreateShortcut "$SMPROGRAMS\MiddlewareConsole\MiddlewareConsole.lnk" "$INSTDIR\MiddlewareConsole.exe" "" "$INSTDIR\MiddlewareConsole.exe"
  CreateShortcut "$SMPROGRAMS\MiddlewareConsole\Uninstall MiddlewareConsole.lnk" "$INSTDIR\Uninstall.exe" "" "$INSTDIR\Uninstall.exe"
  CreateShortcut "$DESKTOP\MiddlewareConsole.lnk" "$INSTDIR\MiddlewareConsole.exe" "" "$INSTDIR\MiddlewareConsole.exe"

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  WriteRegStr HKCU "Software\MiddlewareConsole" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "Software\MiddlewareConsole" "Version" "${VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MiddlewareConsole" "DisplayName" "MiddlewareConsole"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MiddlewareConsole" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MiddlewareConsole" "Publisher" "MiddlewareConsole"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MiddlewareConsole" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MiddlewareConsole" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MiddlewareConsole" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MiddlewareConsole" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MiddlewareConsole" "NoRepair" 1

SectionEnd

Section "Uninstall"

  ; Keep data by default; silent uninstall never prompts and keeps all runtime data.
  ${If} ${Silent}
    Goto keepData
  ${EndIf}
  MessageBox MB_YESNO "Also delete ALL data (components, data, logs and bundled downloads)?`r`nChoose No to remove only the program and shortcuts; all data is kept." IDYES deleteAll IDNO keepData
  Goto keepData

  deleteAll:
    RMDir /r "$INSTDIR"
    Goto done

  keepData:
    Delete "$INSTDIR\MiddlewareConsole.exe"
    RMDir /r "$INSTDIR\app"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"

  done:
  Delete "$DESKTOP\MiddlewareConsole.lnk"
  RMDir /r "$SMPROGRAMS\MiddlewareConsole"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MiddlewareConsole"
  DeleteRegKey HKCU "Software\MiddlewareConsole"

SectionEnd
