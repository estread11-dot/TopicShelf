; Установщик для Windows 10 и 11. Собирается сценарием build.ps1.

#define Name "По полочкам"
#define Site "https://github.com/estread11-dot/TopicShelf"

[Setup]
AppId={{C072885B-7A53-4CF1-BCF0-15F40488D8F4}
AppName={#Name}
AppVersion={#Version}
AppVerName={#Name} {#Version}
AppPublisher=TopicShelf contributors
AppPublisherURL={#Site}
AppUpdatesURL={#Site}/releases
AppSupportURL={#Site}/issues
VersionInfoVersion={#Version}
VersionInfoDescription=Установка программы «{#Name}»
; Программа ставится только для того, кто её запустил, поэтому права администратора не нужны.
PrivilegesRequired=lowest
DefaultDirName={autopf}\TopicShelf
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableWelcomePage=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\build
OutputBaseFilename=TopicShelf-Setup
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
CloseApplications=no
WizardStyle=modern
WizardImageFile=pictures\side-*.png
WizardSmallImageFile=pictures\corner-*.png
SetupIconFile=..\src\TopicShelf\Assets\app.ico
UninstallDisplayIcon={app}\TopicShelf.exe
UninstallDisplayName={#Name}

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[Messages]
WelcomeLabel1={#Name}
WelcomeLabel2=Программа загружает файлы из папок на компьютере в категории вашей группы Telegram.%n%nУстановка займёт около минуты.%n%nПрограмма работает через официальный API Telegram, но сама неофициальная: с Telegram она не связана.
WizardSelectTasks=Ярлыки и запуск
SelectTasksDesc=Что ещё сделать при установке?
SelectTasksLabel2=Отметьте нужное и нажмите «Установить».
FinishedHeadingLabel=Программа установлена
FinishedLabelNoIcons=Найти её можно в меню «Пуск».%n%nПри первом запуске понадобятся ваши api_id и api_hash, держите листок с ними под рукой.
FinishedLabel=Найти её можно на рабочем столе и в меню «Пуск».%n%nПри первом запуске понадобятся ваши api_id и api_hash, держите листок с ними под рукой.
ConfirmUninstall=Удалить программу «%1»? Главная папка и файлы в ней останутся на месте.
UninstalledAll=Программа «%1» удалена.

[Tasks]
Name: "desktop"; Description: "Ярлык программы на рабочем столе"
Name: "folder"; Description: "Ярлык главной папки на рабочем столе"
; В настройках программы это потом можно изменить, поэтому при обновлении не спрашиваем.
Name: "autostart"; Description: "Запускать вместе с Windows, чтобы файлы загружались сами"; Flags: unchecked; Check: IsFirst

[InstallDelete]
; От прошлой версии могли остаться библиотеки, которых в новой уже нет.
Type: files; Name: "{app}\*.dll"

[Files]
Source: "..\build\app\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Dirs]
Name: "{code:RootFolder}"; Flags: uninsneveruninstall; Check: IsFirst

[Icons]
Name: "{autoprograms}\{#Name}"; Filename: "{app}\TopicShelf.exe"
Name: "{autodesktop}\{#Name}"; Filename: "{app}\TopicShelf.exe"; Tasks: desktop
Name: "{autodesktop}\Папки для Telegram"; Filename: "{app}\TopicShelf.exe"; Parameters: "--folder"; IconFilename: "{sys}\imageres.dll"; IconIndex: 3; Tasks: folder

[Registry]
Root: HKCU; Subkey: "Software\TopicShelf"; ValueType: string; ValueName: "Root"; ValueData: "{code:RootFolder}"; Check: IsFirst
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TopicShelf"; ValueData: """{app}\TopicShelf.exe"" --tray"; Tasks: autostart; Check: IsFirst
; Запуск вместе с Windows мог включить и сам пользователь в настройках. При удалении убираем его в любом случае.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "TopicShelf"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\TopicShelf.exe"; Description: "Открыть программу"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\TopicShelf.exe"; Parameters: "--quit"; Flags: waituntilterminated; RunOnceId: "Quit"

[Code]
const
  Memory = 'Software\TopicShelf';

var
  First: Boolean;
  RootPage: TInputDirWizardPage;

function DataFolder: String;
begin
  Result := ExpandConstant('{localappdata}\TopicShelf');
end;

{ Первая установка. При обновлении главная папка уже выбрана, и трогать её нельзя. }
function IsFirst: Boolean;
begin
  Result := First;
end;

function InitializeSetup: Boolean;
begin
  First := not RegValueExists(HKCU, Memory, 'Root') and not FileExists(DataFolder + '\settings.json');
  Result := True;
end;

function RootFolder(Param: String): String;
begin
  Result := RemoveBackslashUnlessRoot(Trim(RootPage.Values[0]));
end;

function IsInside(Folder, Place: String): Boolean;
begin
  Result := (Place <> '') and (Pos(Uppercase(AddBackslash(Place)), Uppercase(AddBackslash(Folder))) = 1);
end;

{ Те же правила, что и в самой программе, см. Places.Refusal. }
function Refusal(Folder: String): String;
begin
  Result := '';
  if not DirExists(AddBackslash(ExtractFileDrive(Folder))) then
    Result := 'Такого диска нет. Выберите другой.'
  else if CompareText(AddBackslash(ExtractFileDrive(Folder)), AddBackslash(Folder)) = 0 then
    Result := 'Весь диск выбрать нельзя. Укажите на нём отдельную папку.'
  else if IsInside(Folder, GetEnv('SystemRoot')) or IsInside(Folder, GetEnv('ProgramFiles')) or IsInside(Folder, GetEnv('ProgramFiles(x86)'))
    or IsInside(Folder, GetEnv('ProgramW6432')) or IsInside(Folder, GetEnv('APPDATA')) or IsInside(Folder, GetEnv('LOCALAPPDATA')) then
    Result := 'Это папка Windows или программ. Выберите другую.'
  else if CompareText(AddBackslash(Folder), AddBackslash(GetEnv('USERPROFILE'))) = 0 then
    Result := 'Это ваша личная папка целиком. Укажите внутри неё отдельную.';
end;

procedure InitializeWizard;
begin
  RootPage := CreateInputDirPage(wpWelcome, 'Главная папка', 'Где будут лежать папки групп и категорий?',
    'Программа создаст эту папку, а в ней по папке для каждой вашей группы Telegram с папками категорий внутри. ' +
    'Всё, что вы туда положите, она загрузит в Telegram и сотрёт с компьютера.' + #13#10#13#10 +
    'Лучше оставить как есть. Папку, где уже лежат нужные вам файлы, не выбирайте.', False, '{#Name}');
  RootPage.Add('');
  RootPage.Values[0] := ExpandConstant('{param:ROOT|{%USERPROFILE}\{#Name}}');
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = RootPage.ID) and not First;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Problem: String;
begin
  Result := True;
  if CurPageID <> RootPage.ID then Exit;
  Problem := Refusal(RootFolder(''));
  if Problem <> '' then
  begin
    MsgBox(Problem, mbError, MB_OK);
    Result := False;
  end
  else if IsInside(RootFolder(''), GetEnv('OneDrive')) then
    Result := MsgBox('Эта папка лежит в OneDrive. Файлы сначала закачаются в облако, а когда программа сотрёт их с компьютера, исчезнут и оттуда.' + #13#10#13#10 +
      'Всё равно выбрать её?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpSelectTasks then WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
end;

{ Работающую программу просим закрыться и ждём: она запомнит, сколько уже загружено. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  if FileExists(ExpandConstant('{app}\TopicShelf.exe')) then
    Exec(ExpandConstant('{app}\TopicShelf.exe'), '--quit', '', SW_SHOWNORMAL, ewWaitUntilTerminated, Code);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep <> usPostUninstall) or not DirExists(DataFolder) then Exit;
  if SuppressibleMsgBox('Стереть и память программы: вход в Telegram, ключи и список загруженных файлов?' + #13#10#13#10 +
    'Если собираетесь поставить программу снова, нажмите «Нет». Тогда она не попросит всё заново и не загрузит одни и те же файлы второй раз.',
    mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) <> IDYES then Exit;
  DelTree(DataFolder, True, True, True);
  RegDeleteKeyIncludingSubkeys(HKCU, Memory);
end;
