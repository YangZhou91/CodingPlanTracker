Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!ifndef APP_VERSION
  !error "APP_VERSION is required"
!endif
!ifndef APP_EXE
  !error "APP_EXE is required"
!endif
!ifndef OUTPUT_FILE
  !error "OUTPUT_FILE is required"
!endif

Name "PlanMeter ${APP_VERSION}"
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\PlanMeter"
InstallDirRegKey HKCU "Software\PlanMeter\Installer" "InstallLocation"
RequestExecutionLevel user
SetCompressor /SOLID lzma
ShowInstDetails show
ShowUninstDetails show
!define MUI_ABORTWARNING
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Function .onInit
  SetShellVarContext current
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "PlanMeter Setup requires Windows x64." /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  ; Do not forcibly close an active PlanMeter session.
  System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "Local\PlanMeter_SingleInstance") p.r0'
  ${If} $0 != 0
    System::Call 'kernel32::CloseHandle(p r0)'
    MessageBox MB_OK|MB_ICONEXCLAMATION "Close PlanMeter before installing or upgrading." /SD IDOK
    SetErrorLevel 3
    Abort
  ${EndIf}
FunctionEnd

Section "PlanMeter" SEC_MAIN
  SetShellVarContext current
  SetOutPath "$INSTDIR"
  ClearErrors
  File /oname=PlanMeter.exe "${APP_EXE}"
  ${If} ${Errors}
    SetErrorLevel 4
    Abort
  ${EndIf}
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\PlanMeter\Installer" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter" "DisplayName" "PlanMeter"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter" "Publisher" "PlanMeter"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter" "DisplayIcon" "$INSTDIR\PlanMeter.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter" "NoRepair" 1
  CreateDirectory "$SMPROGRAMS\PlanMeter"
  CreateShortCut "$SMPROGRAMS\PlanMeter\PlanMeter.lnk" "$INSTDIR\PlanMeter.exe"
  CreateShortCut "$SMPROGRAMS\PlanMeter\Uninstall.lnk" "$INSTDIR\Uninstall.exe"
  ; Respect existing opt-in. New installation must not enable startup automatically.
  IfFileExists "$SMSTARTUP\PlanMeter.lnk" 0 +2
    CreateShortCut "$SMSTARTUP\PlanMeter.lnk" "$INSTDIR\PlanMeter.exe"
SectionEnd

Function un.onInit
  SetShellVarContext current
  System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "Local\PlanMeter_SingleInstance") p.r0'
  ${If} $0 != 0
    System::Call 'kernel32::CloseHandle(p r0)'
    MessageBox MB_OK|MB_ICONEXCLAMATION "Close PlanMeter before uninstalling." /SD IDOK
    SetErrorLevel 3
    Abort
  ${EndIf}
FunctionEnd

Section "Uninstall"
  SetShellVarContext current
  Delete "$SMSTARTUP\PlanMeter.lnk"
  Delete "$SMPROGRAMS\PlanMeter\PlanMeter.lnk"
  Delete "$SMPROGRAMS\PlanMeter\Uninstall.lnk"
  RMDir "$SMPROGRAMS\PlanMeter"
  Delete "$INSTDIR\PlanMeter.exe"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter"
  DeleteRegKey HKCU "Software\PlanMeter\Installer"
  ; Retain user settings, provider credentials and staged update files.
SectionEnd
