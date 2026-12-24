<#
.SYNOPSIS
  build-installer.ps1 — 用 Inno Setup 编译一键安装器 setup.exe
.DESCRIPTION
  1. 校验 dist/（build-dist.ps1 产物）存在
  2. 从 package.json 读版本号，生成 installer.iss
  3. ISCC.exe 编译 → hank-setup-v<版本>.exe
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File build-installer.ps1
.NOTES
  2026-08-25 新建：安装器 = Inno 外壳(文件部署/快捷方式/卸载) + install.ps1(环境配置向导)
  前置：先跑 build-dist.ps1 生成 dist/
#>
param(
  # 2026-10-27: v1.11.0-fix —— 版本号不升（这是修正，不是新版本），产物名带 -fix 以示区别
  [string]$ArtifactSuffix = ""
)
$ErrorActionPreference = "Stop"
$ROOT = $PSScriptRoot
if (-not $ROOT) { $ROOT = "D:\new-acad" }

# ---------- 0. 定位 ISCC.exe ----------
$candidates = @(
  "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
  "C:\Program Files\Inno Setup 6\ISCC.exe",
  "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$ISCC = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $ISCC) { Write-Host "[FAIL] 未找到 ISCC.exe，请先安装 Inno Setup 6" -ForegroundColor Red; exit 1 }
Write-Host "[OK] ISCC: $ISCC" -ForegroundColor Green

# ---------- 1. 校验 dist/ ----------
$DIST = "$ROOT\dist"
if (-not (Test-Path "$DIST\install.ps1")) { Write-Host "[FAIL] dist/ 不完整（缺 install.ps1），先跑 build-dist.ps1" -ForegroundColor Red; exit 1 }
Write-Host "[OK] dist/: $DIST" -ForegroundColor Green

# ---------- 2. 版本号 ----------
$VERSION = try { ([System.IO.File]::ReadAllText("$ROOT\package.json", [System.Text.Encoding]::UTF8) | ConvertFrom-Json).version } catch { "0.0.0" }
$SUFFIX = if ($ArtifactSuffix) { "-" + $ArtifactSuffix } else { "" }
$ARTIFACT = "v$VERSION$SUFFIX"
Write-Host "===== 编译安装器 $ARTIFACT =====" -ForegroundColor Cyan

# ---------- 3. 生成 installer.iss ----------
$ISS = @"
; Hank 安装器定义（由 build-installer.ps1 自动生成，勿手改）
#define MyAppName "Hank"
#define MyAppVersion "$VERSION"
#define MyAppPublisher "Hank"
#define MyAppExeName "使用手册.html"

[Setup]
AppId={{8A3C9E21-2F5B-4D6E-9C1A-AC0D81D62026}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\Hank
DefaultGroupName=Hank
DisableProgramGroupPage=no
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#SourcePath}
OutputBaseFilename=hank-setup-$ARTIFACT
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=Hank {#MyAppVersion}
UninstallDisplayIcon={app}\node.exe
; 2026-12-21 (Marketplace review): app icon. Source: tools/make-icon.py -> tools\public-templates\icon.ico
SetupIconFile=$ROOT\tools\public-templates\icon.ico
CloseApplications=no
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "{#SourcePath}tools\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.CleanUserDataPrompt=卸载 Hank 前，请选择怎么处理你的数据。\n\n“是” = 删除个人数据：AI 服务密钥、程序配置、项目文件、AI 记忆和本机用户知识库（user-knowledge\ 及其缓存）。删除后无法恢复。\n“否” = 只卸载程序，保留这些数据，方便以后重装（推荐）。\n\n无论选哪个，程序文件、旧插件和运行日志都会清理。
english.CleanUserDataPrompt=Before removing Hank, what should happen to your data?\n\nYes = delete personal data: AI service keys, app settings, project files, AI memory and the local user knowledge base (user-knowledge\ and its cache). This cannot be undone.\nNo = uninstall the program only and keep this data for a future reinstall (recommended).\n\nEither way, program files, old plugin files and runtime logs are removed.
chinesesimplified.UninstallCleanDone=Hank 已卸载，程序文件和个人数据都已删除。\n\n如果这个文件夹还在，可以直接删除：\n%1
chinesesimplified.UninstallKeepDone=Hank 已卸载，程序文件已清理。\n\n你的数据保留在这个文件夹：\n%1\n\n包括：配置、项目文件、AI 记忆和用户知识库。\n以后重装可以直接接着用；不需要时再手动删除这个文件夹。
english.UninstallCleanDone=Hank has been uninstalled. Program files and personal data were removed.\n\nIf this folder still exists, you can delete it: %1
english.UninstallKeepDone=Hank has been uninstalled. Program files were removed.\n\nYour data is still in this folder:\n%1\n\nIt includes your settings, project files, AI memory and your knowledge base.\nA future reinstall can pick it up; delete the folder manually when you no longer need it.

[Files]
Source: "{#SourcePath}\dist\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion; Excludes: "uninstall.ps1,config.json,server\memory\agent-memory.md,server\memory\knowledge.md"
Source: "{#SourcePath}\dist\config.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "{#SourcePath}\dist\server\memory\agent-memory.md"; DestDir: "{app}\server\memory"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "{#SourcePath}\dist\server\memory\knowledge.md"; DestDir: "{app}\server\memory"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "{#SourcePath}\tools\pre-install.ps1"; DestDir: "{tmp}"; Flags: dontcopy

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\install.ps1"" -Locale {language}"; WorkingDir: "{app}"; StatusMsg: "运行环境配置向导（检查 C3D/注册自启/配置 AI）..."; Flags: postinstall skipifsilent; Description: "运行环境配置向导（推荐：检查 C3D + 注册自启 + 配置 AI）"
Filename: "{app}\使用手册.html"; Flags: postinstall skipifsilent shellexec; Description: "查看使用手册"

[Icons]
Name: "{group}\使用手册"; Filename: "{app}\使用手册.html"
Name: "{group}\卸载 Hank"; Filename: "{uninstallexe}"

[UninstallDelete]
Type: files; Name: "{app}\server\start-relay-hidden.vbs"

[Code]
var
  CleanUserData: Boolean;

function InitializeUninstall(): Boolean;
var
  Answer: Integer;
begin
  Result := True;
  CleanUserData := False;
  if not UninstallSilent then
  begin
    Answer := MsgBox(ExpandConstant('{cm:CleanUserDataPrompt}'), mbConfirmation, MB_YESNO);
    CleanUserData := (Answer = IDYES);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  ScriptPath: String;
begin
  Result := '';
  ExtractTemporaryFile('pre-install.ps1');
  ScriptPath := ExpandConstant('{tmp}\pre-install.ps1');
  ResultCode := 1;
  if not Exec('powershell.exe',
    '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath + '" -Root "' + ExpandConstant('{app}') + '"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := 'Could not prepare the existing installation.';
  if ResultCode <> 0 then
    Result := 'The old Hank relay is still running. Close AutoCAD and retry.';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  Args: String;
  AppPath: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    Args := '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\uninstall-pre.ps1') + '"';
    if CleanUserData then
      Args := Args + ' -CleanUserData';
    Exec('powershell.exe', Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    AppPath := ExpandConstant('{app}');
    if CleanUserData then
      MsgBox(ExpandConstant('{cm:UninstallCleanDone,' + AppPath + '}'), mbInformation, MB_OK)
    else
      MsgBox(ExpandConstant('{cm:UninstallKeepDone,' + AppPath + '}'), mbInformation, MB_OK);
  end;
end;
"@
$ISS_PATH = "$ROOT\installer.iss"
[System.IO.File]::WriteAllText($ISS_PATH, $ISS, (New-Object System.Text.UTF8Encoding $false))
Write-Host "[OK] 生成 installer.iss" -ForegroundColor Green

# ---------- 4. ISCC 编译 ----------
& $ISCC $ISS_PATH
if ($LASTEXITCODE -ne 0) { Write-Host "[FAIL] ISCC 编译失败 (code $LASTEXITCODE)" -ForegroundColor Red; exit $LASTEXITCODE }

$OUT = "$ROOT\hank-setup-$ARTIFACT.exe"
if (Test-Path $OUT) {
  $sz = (Get-Item $OUT).Length
  Write-Host "[OK] 安装器: $OUT ($([math]::Round($sz/1MB,1)) MB)" -ForegroundColor Green
} else {
  Write-Host "[FAIL] 未找到输出文件 $OUT" -ForegroundColor Red; exit 1
}

# 2026-09-11: 编完安装器后自动并入同目录 Hank-v<版本>.zip（异机一步到位；先跑 build-dist.ps1 -Zip）
$zipPath = "$ROOT\hank-$ARTIFACT.zip"
if (Test-Path $zipPath) {
  Add-Type -AssemblyName System.IO.Compression.FileSystem
  $zipEntry = "hank-setup-$ARTIFACT.exe"
  $za = [System.IO.Compression.ZipFile]::Open($zipPath, 'Update')
  try {
    $old = $za.GetEntry($zipEntry)
    if ($old) { $old.Delete() }
    [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $OUT, $zipEntry)
    Write-Host "[OK] 安装器已并入 zip: $zipPath" -ForegroundColor Green
  } finally { $za.Dispose() }
} else {
  Write-Host "[WARN] 未找到 $zipPath —— 安装器未并入 zip（先跑 build-dist.ps1 -Zip）" -ForegroundColor Yellow
}
