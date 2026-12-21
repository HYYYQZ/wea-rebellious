[Setup]
AppId=WEA.Rebellious.Windows
AppName=进击的牛马
AppVersion=0.1.0-alpha.4
AppPublisher=WEA project contributors
VersionInfoVersion=0.1.0.4
VersionInfoTextVersion=0.1.0-alpha.4
VersionInfoProductTextVersion=0.1.0-alpha.4
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
PrivilegesRequired=admin
DefaultDirName={code:DefaultInstallDir}
DisableDirPage=no
AllowRootDirectory=no
DisableProgramGroupPage=yes
WizardStyle=modern dynamic
LicenseFile=INSTALL-AGREEMENT.zh-CN.txt
OutputDir=output
OutputBaseFilename=WEA-0.1.0-alpha.4-Windows-x64-Setup
Compression=lzma2/max
SolidCompression=yes
CloseApplications=no
RestartApplications=no
UninstallDisplayIcon={app}\WEA.exe
SetupLogging=yes

[Languages]
Name: "zhcn"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; Flags: unchecked
Name: "startmenuicon"; Description: "创建开始菜单快捷方式"; Flags: unchecked

[Icons]
Name: "{autodesktop}\进击的牛马"; Filename: "{app}\WEA.exe"; WorkingDir: "{app}"; Tasks: desktopicon
Name: "{autoprograms}\进击的牛马"; Filename: "{app}\WEA.exe"; WorkingDir: "{app}"; Tasks: startmenuicon

[Files]
Source: "payload\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "INSTALL-AGREEMENT.zh-CN.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "installer-engine-license.txt"; DestDir: "{app}\third-party-notices"; Flags: ignoreversion
Source: "installer-engine-NOTICE.txt"; DestDir: "{app}\third-party-notices"; Flags: ignoreversion

[Code]
function DefaultInstallDir(Param: String): String;
begin
  if DirExists('D:\') then
    Result := 'D:\Program Files\WEA'
  else
    Result := ExpandConstant('{autopf}\WEA');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Entry: TFindRec;
  Target: String;
begin
  Result := '';
  Target := AddBackslash(ExpandConstant('{app}'));
  if FindFirst(Target + '*', Entry) then
  try
    repeat
      if (Entry.Name <> '.') and (Entry.Name <> '..') then
      begin
        Result := '为避免覆盖现有文件，首次安装请选择新目录或空目录。';
        Break;
      end;
    until not FindNext(Entry);
  finally
    FindClose(Entry);
  end;
end;
