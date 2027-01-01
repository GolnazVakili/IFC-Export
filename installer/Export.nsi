; Per-user setup for the Revit 2025 Export add-in.
; Build with installer\Build-Installer.ps1, which passes STAGE, OUTFILE, and PRODUCT_VERSION.

Unicode true
ManifestDPIAware true
SetCompressor /SOLID lzma

!ifndef STAGE
  !error "STAGE is required"
!endif
!ifndef OUTFILE
  !error "OUTFILE is required"
!endif
!ifndef PRODUCT_VERSION
  !define PRODUCT_VERSION "1.0.0.0"
!endif

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"

!insertmacro GetSize

Name "Export"
OutFile "${OUTFILE}"
InstallDir "$APPDATA\Autodesk\Revit\Addins\2025"
InstallDirRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export" "InstallLocation"
RequestExecutionLevel user
BrandingText "Export"

VIProductVersion "${PRODUCT_VERSION}"
VIAddVersionKey "ProductName" "Export"
VIAddVersionKey "CompanyName" "Metropolitan CIM"
VIAddVersionKey "FileDescription" "Export setup for Revit 2025"
VIAddVersionKey "FileVersion" "${PRODUCT_VERSION}"
VIAddVersionKey "ProductVersion" "${PRODUCT_VERSION}"
VIAddVersionKey "LegalCopyright" "Metropolitan CIM"

!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "Export setup"
!define MUI_WELCOMEPAGE_TEXT "This installs Export for Revit 2025 for the current Windows user.$\r$\n$\r$\nClose Revit before you continue. Revit keeps the add-in file locked.$\r$\n$\r$\nThe Automation tab will show glTF, XKT, IFC, and About."
!define MUI_FINISHPAGE_TITLE "Export is installed"
!define MUI_FINISHPAGE_TEXT "Restart Revit, then open the Automation tab.$\r$\n$\r$\nExport XKT also needs Node.js and:$\r$\nnpm install -g @xeokit/xeokit-convert"
!define MUI_UNCONFIRMPAGE_TEXT_TOP "Export will be removed from Revit 2025 for the current Windows user."

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

!macro CheckRevit UN Message
Function ${UN}CheckRevit
  nsExec::ExecToStack 'cmd /c tasklist /NH /FI "IMAGENAME eq Revit.exe" | find /I "Revit.exe"'
  Pop $0
  Pop $1
  ${If} $0 == 0
    ${IfNot} ${Silent}
      MessageBox MB_OK|MB_ICONEXCLAMATION "${Message}"
    ${EndIf}
    Abort
  ${EndIf}
FunctionEnd
!macroend

!insertmacro CheckRevit "" "Close Revit before installing Export. Revit keeps the add-in file locked."
!insertmacro CheckRevit "un." "Close Revit before uninstalling Export. Revit keeps the add-in file locked."

Function .onInit
  Call CheckRevit
FunctionEnd

Function un.onInit
  Call un.CheckRevit
FunctionEnd

Section "Export"
  SetOutPath "$INSTDIR"
  File "${STAGE}\MetroCIM.addin"

  SetOutPath "$INSTDIR\MetroCIM"
  File "${STAGE}\*.dll"
  !ifdef INCLUDE_JSON
    File "${STAGE}\*.json"
  !endif

  Delete "$INSTDIR\RevitXKT.addin"

  SetOutPath "$LOCALAPPDATA\Export"
  WriteUninstaller "$LOCALAPPDATA\Export\Uninstall-Export.exe"

  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export" "DisplayName" "Export"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export" "Publisher" "Metropolitan CIM"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export" "DisplayVersion" "${PRODUCT_VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export" "UninstallString" '"$LOCALAPPDATA\Export\Uninstall-Export.exe"'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export" "InstallLocation" "$INSTDIR"
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export" "NoRepair" 1

  ${GetSize} "$INSTDIR\MetroCIM" "/S=0K" $0 $1 $2
  IntOp $0 $0 + 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export" "EstimatedSize" $0

  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MetroCIM"
SectionEnd

Section "Uninstall"
  Delete "$INSTDIR\MetroCIM.addin"
  Delete "$INSTDIR\RevitXKT.addin"
  RMDir /r "$INSTDIR\MetroCIM"
  Delete "$LOCALAPPDATA\Export\Uninstall-Export.exe"
  RMDir "$LOCALAPPDATA\Export"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Export"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MetroCIM"
SectionEnd
