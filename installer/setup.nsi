; Muv-Luv Girls Garden X — русская версия: установщик лаунчера
; makensis -DVERSION=1.0.0 setup.nsi
Unicode true
SetCompressor /SOLID lzma
ManifestDPIAware true
RequestExecutionLevel admin

!ifndef VERSION
  !define VERSION "1.0.0"
!endif
!define APPNAME "Muv-Luv Girls Garden X RU"
!define DISPLAYNAME "Muv-Luv Girls Garden X — русская версия"
!define PUBLISHER "NightwhisperTL"
!define EXE "GGXLauncher.exe"
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\GGXRU"
!define BOOSTY "https://boosty.to/nightwhispertl/donate"
!define TELEGRAM "https://t.me/NightwhisperTL"

SetFont "Tahoma" 10
Name "${DISPLAYNAME}"
Caption "${DISPLAYNAME} — установка"
!ifdef DEV
OutFile "out\MuvLuvGGX_RU_Setup_${VERSION}_DEV.exe"
!else
OutFile "out\MuvLuvGGX_RU_Setup_${VERSION}.exe"
!endif
InstallDir "$PROGRAMFILES64\${APPNAME}"
InstallDirRegKey HKLM "${UNINST_KEY}" "InstallLocation"
BrandingText "Перевод: NightwhisperTL"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${DISPLAYNAME}"
VIAddVersionKey "CompanyName" "${PUBLISHER}"
VIAddVersionKey "FileDescription" "Установщик лаунчера русской версии"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Фанатский перевод NightwhisperTL"

!include "MUI2.nsh"
!include "nsDialogs.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"

!define MUI_ICON "icon.ico"
!define MUI_UNICON "icon.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "sidebar.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "sidebar.bmp"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP_STRETCH "FitControl"
!define MUI_HEADERIMAGE_UNBITMAP_STRETCH "FitControl"
!define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH "AspectFitHeight"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP_STRETCH "AspectFitHeight"
!define MUI_HEADERIMAGE_BITMAP "header.bmp"
!define MUI_HEADERIMAGE_UNBITMAP "header.bmp"
!define MUI_ABORTWARNING
!define MUI_ABORTWARNING_TEXT "Прервать установку?"

Var Edition        ; erolabs | steam
Var RadioEro
Var RadioSteam
Var AgeOk
Var AgeYes
Var AgeNo
Var Underage

; ---------------------------------------------------------------- pages
!define MUI_WELCOMEPAGE_TITLE "Muv-Luv Girls Garden X$\r$\nрусская версия"
!define MUI_WELCOMEPAGE_TEXT "Установщик поставит лаунчер русской версии игры.$\r$\n$\r$\nЛаунчер сам установит русификатор и будет обновлять его, а для версии Ero Labs — ещё и саму игру.$\r$\n$\r$\nПеревод: NightwhisperTL$\r$\n$\r$\nНажмите «Далее», чтобы продолжить."
!define MUI_PAGE_CUSTOMFUNCTION_SHOW WelcomeShow
!insertmacro MUI_PAGE_WELCOME
Page custom EditionPage EditionLeave
Page custom AgePage AgeLeave
Page custom RickPage RickLeave
!define MUI_PAGE_HEADER_TEXT "Папка установки"
!define MUI_PAGE_HEADER_SUBTEXT "Куда установить лаунчер"
!define MUI_DIRECTORYPAGE_TEXT_TOP "Лаунчер будет установлен в указанную папку. Для версии Ero Labs игра будет скачана в подпапку Game (около 3 ГБ). Папку игры можно поменять позже в настройках лаунчера."
!insertmacro MUI_PAGE_DIRECTORY
Page custom BoostyPage
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "Установка завершена"
!define MUI_FINISHPAGE_TEXT "Лаунчер установлен.$\r$\n$\r$\nПри первом запуске он скачает русификатор$\r$\n(а для Ero Labs — и игру)."
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "Запустить лаунчер"
!define MUI_FINISHPAGE_RUN_FUNCTION RunLauncher
!define MUI_FINISHPAGE_SHOWREADME
!define MUI_FINISHPAGE_SHOWREADME_TEXT "Создать ярлык на рабочем столе"
!define MUI_FINISHPAGE_SHOWREADME_FUNCTION DesktopShortcut
!define MUI_FINISHPAGE_LINK "Наш Telegram: t.me/NightwhisperTL"
!define MUI_FINISHPAGE_LINK_LOCATION "${TELEGRAM}"
!define MUI_PAGE_CUSTOMFUNCTION_SHOW FinishShow
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "Russian"

; ---------------------------------------------------------------- welcome/finish: grey body, so it differs from the white title bar
!define PAGEBG "F0F0F0"
Function WelcomeShow
  SetCtlColors $mui.WelcomePage "000000" "${PAGEBG}"
  SetCtlColors $mui.WelcomePage.Title "000000" "${PAGEBG}"
  SetCtlColors $mui.WelcomePage.Text "000000" "${PAGEBG}"
FunctionEnd

Function FinishShow
  SetCtlColors $mui.FinishPage "000000" "${PAGEBG}"
  SetCtlColors $mui.FinishPage.Title "000000" "${PAGEBG}"
  SetCtlColors $mui.FinishPage.Text "000000" "${PAGEBG}"
  SetCtlColors $mui.FinishPage.Run "000000" "${PAGEBG}"
  SetCtlColors $mui.FinishPage.ShowReadme "000000" "${PAGEBG}"
  SetCtlColors $mui.FinishPage.Link "000080" "${PAGEBG}"
FunctionEnd

; ---------------------------------------------------------------- init
Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "Игра работает только на 64-битной Windows."
    Abort
  ${EndIf}
  SetRegView 64
  InitPluginsDir
  File "/oname=$PLUGINSDIR\tl96.bmp" "tl96.bmp"
  StrCpy $Edition "erolabs"
  StrCpy $AgeOk "0"
  StrCpy $Underage "0"
  ; previous install: keep its edition
  ReadRegStr $0 HKLM "${UNINST_KEY}" "Edition"
  ${If} $0 == "steam"
    StrCpy $Edition "steam"
  ${EndIf}
FunctionEnd

; ---------------------------------------------------------------- edition
Function EditionPage
  !insertmacro MUI_HEADER_TEXT "Версия игры" "Для какой версии игры ставим русификатор?"
  nsDialogs::Create 1018
  Pop $0
  ${NSD_CreateRadioButton} 0 0 100% 14u "Ero Labs — полная версия (18+)"
  Pop $RadioEro
  ${NSD_CreateLabel} 14u 16u -14u 30u "Лаунчер сам скачает игру с Ero Labs, установит русификатор и будет обновлять и игру, и перевод."
  Pop $0
  ${NSD_CreateRadioButton} 0 56u 100% 14u "Steam — версия из Steam"
  Pop $RadioSteam
  ${NSD_CreateLabel} 14u 72u -14u 30u "Игру ставит и обновляет Steam. Лаунчер найдёт её, установит русификатор и будет обновлять только его."
  Pop $0
  ${If} $Edition == "steam"
    ${NSD_Check} $RadioSteam
  ${Else}
    ${NSD_Check} $RadioEro
  ${EndIf}
  nsDialogs::Show
FunctionEnd

Function EditionLeave
  ${NSD_GetState} $RadioSteam $0
  ${If} $0 == ${BST_CHECKED}
    StrCpy $Edition "steam"
  ${Else}
    StrCpy $Edition "erolabs"
  ${EndIf}
FunctionEnd

; ---------------------------------------------------------------- 18+

Function AgePage
  ${If} $Edition == "steam"
    Abort ; Steam edition is all-ages
  ${EndIf}
  !insertmacro MUI_HEADER_TEXT "Возрастное ограничение 18+" "Версия Ero Labs содержит материалы для взрослых"
  nsDialogs::Create 1018
  Pop $0
  ${NSD_CreateLabel} 0 0 100% 50u "Игра Muv-Luv Girls Garden X (Ero Labs) содержит материалы для взрослых и предназначена только для лиц, достигших 18 лет.$\r$\n$\r$\nПродолжая установку, вы подтверждаете, что вам исполнилось 18 лет и что просмотр таких материалов разрешён законами вашей страны."
  Pop $0
  ${NSD_CreateRadioButton} 0 62u 100% 14u "Мне исполнилось 18 лет"
  Pop $AgeYes
  ${NSD_CreateRadioButton} 0 80u 100% 14u "Мне ещё не исполнилось 18 лет (всё равно продолжить)"
  Pop $AgeNo
  ${If} $AgeOk == "1"
    ${NSD_Check} $AgeYes
  ${EndIf}
  nsDialogs::Show
FunctionEnd

Function AgeLeave
  ${NSD_GetState} $AgeYes $0
  ${NSD_GetState} $AgeNo $1
  ${If} $0 == ${BST_CHECKED}
    StrCpy $AgeOk "1"
    StrCpy $Underage "0"
  ${ElseIf} $1 == ${BST_CHECKED}
    StrCpy $AgeOk "0"
    StrCpy $Underage "1"
  ${Else}
    MessageBox MB_ICONEXCLAMATION "Выберите один из вариантов."
    Abort
  ${EndIf}
FunctionEnd

; ---------------------------------------------------------------- "still continue" → rickroll
Function RickPage
  ${If} $Underage != "1"
    Abort
  ${EndIf}
  !insertmacro MUI_HEADER_TEXT "Ну что ж…" "Специально для вас"
  nsDialogs::Create 1018
  Pop $0
  ${NSD_CreateLabel} 0 10u 100% 80u "Ай-ай-ай 😏$\r$\n$\r$\nДля вас мы подготовили кое-что особенное — оно уже открылось в браузере.$\r$\n$\r$\nА игру ставить пока рано. Возвращайтесь, когда исполнится 18!"
  Pop $0
  GetDlgItem $0 $HWNDPARENT 1
  SendMessage $0 ${WM_SETTEXT} 0 "STR:Закрыть"
  GetDlgItem $0 $HWNDPARENT 3
  EnableWindow $0 0
  ExecShell "open" "https://www.youtube.com/watch?v=dQw4w9WgXcQ"
  nsDialogs::Show
FunctionEnd

Function RickLeave
  Quit
FunctionEnd

; ---------------------------------------------------------------- Boosty
Var BoostyImg
Function BoostyPage
  !insertmacro MUI_HEADER_TEXT "Поддержать проект" "Перевод делается на энтузиазме"
  nsDialogs::Create 1018
  Pop $0
  ${NSD_CreateBitmap} 0 0 64u 64u ""
  Pop $1
  ${NSD_SetBitmap} $1 "$PLUGINSDIR\tl96.bmp" $BoostyImg
  ${NSD_CreateLabel} 72u 0 -72u 74u "Перевод, лаунчер и обновления делает команда NightwhisperTL. На это уходит много сил, времени и денег: перевод и редактура текста, тестирование, сервера.$\r$\n$\r$\nЕсли вам нравится наша работа — поддержите проект на Boosty. Каждая поддержка помогает выпускать обновления быстрее.$\r$\n$\r$\nЭто необязательно: просто нажмите «Установить», чтобы продолжить."
  Pop $0
  ${NSD_CreateButton} 72u 82u 150u 18u "♥  Поддержать на Boosty"
  Pop $0
  ${NSD_OnClick} $0 OpenBoosty
  ${NSD_CreateLink} 72u 106u 150u 12u "Наш Telegram-канал"
  Pop $0
  ${NSD_OnClick} $0 OpenTelegram
  nsDialogs::Show
  ${NSD_FreeBitmap} $BoostyImg
FunctionEnd

Function OpenBoosty
  Pop $0
  ExecShell "open" "${BOOSTY}"
FunctionEnd

Function OpenTelegram
  Pop $0
  ExecShell "open" "${TELEGRAM}"
FunctionEnd


; ---------------------------------------------------------------- install
Section "Лаунчер" SecMain
  SectionIn RO
  SetRegView 64
  SetShellVarContext all
  nsExec::Exec 'taskkill /IM ${EXE} /F'
  Sleep 500

  SetOutPath "$INSTDIR"
  File "${EXE}"
  CreateDirectory "$INSTDIR\Launcher"
  ; settings for the launcher (keeps existing GamePath= lines from an earlier install)
  WriteINIStr "$INSTDIR\Launcher\launcher.ini" "installer" "Edition" "$Edition"
  ${If} $Edition == "erolabs"
    WriteINIStr "$INSTDIR\Launcher\launcher.ini" "installer" "AgeConfirmed" "1"
  ${EndIf}
  WriteINIStr "$INSTDIR\Launcher\uninstall.ini" "game" "Edition" "$Edition"
!ifdef DEV
  WriteINIStr "$INSTDIR\Launcher\launcher.ini" "installer" "Channel" "dev"
!endif

  ; the launcher updates itself and the game without admin rights
  DetailPrint "Настройка прав доступа к папке…"
  nsExec::Exec 'icacls "$INSTDIR" /grant *S-1-5-32-545:(OI)(CI)M /T /C /Q'

  CreateShortCut "$SMPROGRAMS\${DISPLAYNAME}.lnk" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0 SW_SHOWNORMAL "" "${DISPLAYNAME}"

  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayName" "${DISPLAYNAME}"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\${EXE},0"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINST_KEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKLM "${UNINST_KEY}" "URLInfoAbout" "${TELEGRAM}"
  WriteRegStr HKLM "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKLM "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegStr HKLM "${UNINST_KEY}" "Edition" "$Edition"
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKLM "${UNINST_KEY}" "EstimatedSize" "$0"
SectionEnd

Function RunLauncher
  ; start through Explorer so the launcher runs without admin rights
  Exec '"$WINDIR\explorer.exe" "$INSTDIR\${EXE}"'
FunctionEnd

Function DesktopShortcut
  SetShellVarContext all
  CreateShortCut "$DESKTOP\${DISPLAYNAME}.lnk" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0 SW_SHOWNORMAL "" "${DISPLAYNAME}"
  WriteRegDWORD HKLM "${UNINST_KEY}" "DesktopShortcut" 1
FunctionEnd

; ---------------------------------------------------------------- uninstall
Var UEdition
Var UGame

Function un.onInit
  SetRegView 64
FunctionEnd

Section "Uninstall"
  SetRegView 64
  nsExec::Exec 'taskkill /IM ${EXE} /F'
  Sleep 800

  ReadINIStr $UEdition "$INSTDIR\Launcher\uninstall.ini" "game" "Edition"
  ReadINIStr $UGame "$INSTDIR\Launcher\uninstall.ini" "game" "GamePath"
  ${If} $UEdition == ""
    ReadRegStr $UEdition HKLM "${UNINST_KEY}" "Edition"
  ${EndIf}

  ${If} $UEdition == "steam"
    ; remove only the mod from the Steam game folder, the game stays
    ${If} $UGame != ""
    ${AndIf} ${FileExists} "$UGame\BepInEx\core\*.*"
      DetailPrint "Удаление русификатора из $UGame"
      Delete "$UGame\winhttp.dll"
      Delete "$UGame\doorstop_config.ini"
      Delete "$UGame\.doorstop_version"
      Delete "$UGame\changelog.txt"
      RMDir /r "$UGame\BepInEx"
      RMDir /r "$UGame\dotnet"
    ${EndIf}
  ${Else}
    ; Ero Labs: the game was downloaded by the launcher
    ${If} $UGame != ""
    ${AndIf} $UGame != "$INSTDIR\Game"
    ${AndIf} ${FileExists} "$UGame\muv_luv_girlsgardenx_cl.exe"
      MessageBox MB_YESNO|MB_ICONQUESTION "Удалить также игру, скачанную лаунчером?$\r$\n$\r$\n$UGame" /SD IDYES IDNO skipgame
        RMDir /r "$UGame"
      skipgame:
    ${EndIf}
    RMDir /r "$INSTDIR\Game"
    RMDir /r "$INSTDIR\_ggx_staging"
    RMDir /r "$INSTDIR\Game_old"
  ${EndIf}

  ; launcher files (including whatever its self-updates left behind)
  Delete "$INSTDIR\${EXE}"
  Delete "$INSTDIR\${EXE}.old"
  Delete "$INSTDIR\${EXE}.new"
  Delete "$INSTDIR\${EXE}.new.part"
  RMDir /r "$INSTDIR\Launcher"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"

  SetShellVarContext all
  Delete "$DESKTOP\${DISPLAYNAME}.lnk"
  Delete "$SMPROGRAMS\${DISPLAYNAME}.lnk"
  SetShellVarContext current
  Delete "$DESKTOP\${DISPLAYNAME}.lnk"
  Delete "$SMPROGRAMS\${DISPLAYNAME}.lnk"

  DeleteRegKey HKLM "${UNINST_KEY}"
SectionEnd
