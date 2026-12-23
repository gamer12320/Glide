; Build: makensis -DSRC=<publish folder> -DOUT=<Glide-Setup-0.01.exe> glide.nsi
Unicode true
SetCompressor /SOLID lzma
!include MUI2.nsh
!include x64.nsh
Name "Glide 0.01"
OutFile "${OUT}"
RequestExecutionLevel user
InstallDir "$LOCALAPPDATA\Programs\Glide"
!define MUI_ICON "..\src\Glide\Data\glide.ico"
!define MUI_UNICON "..\src\Glide\Data\glide.ico"
!define MUI_FINISHPAGE_RUN "$INSTDIR\Glide.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Glide starten"
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "Dutch"
!define UN "Software\Microsoft\Windows\CurrentVersion\Uninstall\Glide"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "Glide werkt alleen op 64-bits Windows 10 en 11."
    Abort
  ${EndIf}
FunctionEnd

Section
  nsExec::Exec 'taskkill /F /IM Glide.exe'
  Pop $0
  Sleep 500
  SetOutPath "$INSTDIR"
  File /r "${SRC}\*.*"
  WriteUninstaller "$INSTDIR\Verwijderen.exe"
  CreateShortCut "$SMPROGRAMS\Glide.lnk" "$INSTDIR\Glide.exe"
  CreateShortCut "$DESKTOP\Glide.lnk" "$INSTDIR\Glide.exe"
  WriteRegStr HKCU "${UN}" "DisplayName" "Glide"
  WriteRegStr HKCU "${UN}" "DisplayVersion" "0.01"
  WriteRegStr HKCU "${UN}" "DisplayIcon" "$INSTDIR\Glide.exe"
  WriteRegStr HKCU "${UN}" "UninstallString" '"$INSTDIR\Verwijderen.exe"'
  WriteRegDWORD HKCU "${UN}" "NoModify" 1
  WriteRegDWORD HKCU "${UN}" "NoRepair" 1
SectionEnd

Section Uninstall
  nsExec::Exec 'taskkill /F /IM Glide.exe'
  Pop $0
  Sleep 500
  ; Only remove a folder that is really ours.
  IfFileExists "$INSTDIR\Glide.exe" 0 +2
    RMDir /r "$INSTDIR"
  Delete "$SMPROGRAMS\Glide.lnk"
  Delete "$DESKTOP\Glide.lnk"
  DeleteRegKey HKCU "${UN}"
  RMDir /r "$LOCALAPPDATA\Glide"
  RMDir /r "$APPDATA\Glide"
SectionEnd
