; Bidu Care — instalador NSIS (v1.2.3)
; Compilado com makensis na VM Linux. Instala em Program Files com
; elevação, Menu Iniciar, atalho opcional na Área de Trabalho e
; desinstalador em Programas e Recursos. Quarentena/histórico em
; %LOCALAPPDATA%\BiduCare são preservados (apaga só com confirmação).

Unicode True
!include "MUI2.nsh"
!include "LogicLib.nsh"

!define APPNAME "Bidu Care"
!define APPVERSION "1.2.3"
!define PUBLISHER "Fábio Campelo"
!define PAYLOAD "..\publish-v1.2.3"
!define REGUNINSTALL "Software\Microsoft\Windows\CurrentVersion\Uninstall\BiduCare"

Name "${APPNAME}"
OutFile "..\..\your_files\bidu-care\BiduCare-Setup-${APPVERSION}.exe"
InstallDir "$PROGRAMFILES64\Bidu Care"
InstallDirRegKey HKLM "${REGUNINSTALL}" "InstallLocation"
RequestExecutionLevel admin
SetCompressor /SOLID lzma
BrandingText "${APPNAME} ${APPVERSION}"

VIProductVersion "1.2.3.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "CompanyName" "${PUBLISHER}"
VIAddVersionKey "FileDescription" "Instalador do Bidu Care"
VIAddVersionKey "FileVersion" "${APPVERSION}"
VIAddVersionKey "ProductVersion" "${APPVERSION}"
VIAddVersionKey "LegalCopyright" "© 2026 ${PUBLISHER}"

!define MUI_ICON "..\app.ico"
!define MUI_UNICON "..\app.ico"
!define MUI_ABORTWARNING

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\BiduCare.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Abrir o Bidu Care agora"
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH

!insertmacro MUI_LANGUAGE "PortugueseBR"

Function .onInit
  ; Se o app estiver aberto, pede pra fechar antes de atualizar.
  FindWindow $0 "" "Bidu Care"
  ${If} $0 != 0
    MessageBox MB_OKCANCEL|MB_ICONEXCLAMATION \
      "O Bidu Care está aberto. Feche o app e clique em OK pra continuar a instalação." \
      IDOK checkAgain IDCANCEL abortInstall
    abortInstall:
      Abort
    checkAgain:
      FindWindow $0 "" "Bidu Care"
      ${If} $0 != 0
        MessageBox MB_OK|MB_ICONSTOP \
          "O Bidu Care continua aberto. Feche o app e rode o instalador de novo."
        Abort
      ${EndIf}
  ${EndIf}
FunctionEnd

Section "${APPNAME} (obrigatório)" SecMain
  SectionIn RO
  SetShellVarContext all
  ; Atualização limpa: remove a instalação anterior (só a pasta do
  ; programa; dados do usuário em %LOCALAPPDATA% ficam intactos).
  ${If} ${FileExists} "$INSTDIR\BiduCare.exe"
    RMDir /r "$INSTDIR"
  ${EndIf}
  SetOutPath "$INSTDIR"
  File /r "${PAYLOAD}\*.*"
  WriteUninstaller "$INSTDIR\Desinstalar.exe"

  CreateDirectory "$SMPROGRAMS\Bidu Care"
  CreateShortcut "$SMPROGRAMS\Bidu Care\Bidu Care.lnk" "$INSTDIR\BiduCare.exe"
  CreateShortcut "$SMPROGRAMS\Bidu Care\Desinstalar Bidu Care.lnk" "$INSTDIR\Desinstalar.exe"

  WriteRegStr HKLM "${REGUNINSTALL}" "DisplayName" "${APPNAME}"
  WriteRegStr HKLM "${REGUNINSTALL}" "DisplayVersion" "${APPVERSION}"
  WriteRegStr HKLM "${REGUNINSTALL}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKLM "${REGUNINSTALL}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${REGUNINSTALL}" "DisplayIcon" "$INSTDIR\BiduCare.exe"
  WriteRegStr HKLM "${REGUNINSTALL}" "UninstallString" '"$INSTDIR\Desinstalar.exe"'
  WriteRegStr HKLM "${REGUNINSTALL}" "QuietUninstallString" '"$INSTDIR\Desinstalar.exe" /S'
  WriteRegDWORD HKLM "${REGUNINSTALL}" "NoModify" 1
  WriteRegDWORD HKLM "${REGUNINSTALL}" "NoRepair" 1
  ; Tamanho estimado em KB (payload self-contained ~162 MB).
  WriteRegDWORD HKLM "${REGUNINSTALL}" "EstimatedSize" 166000
SectionEnd

Section "Atalho na Área de Trabalho" SecDesktop
  SetShellVarContext all
  CreateShortcut "$DESKTOP\Bidu Care.lnk" "$INSTDIR\BiduCare.exe"
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SecMain} "O Bidu Care completo, em Program Files."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecDesktop} "Cria um atalho na Área de Trabalho (todos os usuários)."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Section "Uninstall"
  SetShellVarContext all
  FindWindow $0 "" "Bidu Care"
  ${If} $0 != 0
    MessageBox MB_OK|MB_ICONEXCLAMATION \
      "Feche o Bidu Care antes de desinstalar e tente de novo."
    Abort
  ${EndIf}

  RMDir /r "$INSTDIR"
  RMDir /r "$SMPROGRAMS\Bidu Care"
  Delete "$DESKTOP\Bidu Care.lnk"
  DeleteRegKey HKLM "${REGUNINSTALL}"

  ; Dados do usuário: preserva por padrão; apaga só se ele confirmar.
  SetShellVarContext current
  ${If} ${FileExists} "$LOCALAPPDATA\BiduCare\*.*"
    MessageBox MB_YESNO|MB_ICONQUESTION \
      "Apagar também a quarentena, o histórico e as configurações em $LOCALAPPDATA\BiduCare?$\n$\nSe clicar em Não, eles ficam guardados pra uma próxima instalação." \
      IDYES deleteData IDNO keepData
    deleteData:
      RMDir /r "$LOCALAPPDATA\BiduCare"
    keepData:
  ${EndIf}
SectionEnd
