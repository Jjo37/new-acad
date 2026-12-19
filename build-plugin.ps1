<#
.SYNOPSIS
  build-plugin.ps1 — 自动检测 C3D 版本并编译插件（P2 跨版本适配）
.DESCRIPTION
  1. 注册表检测 C3D 安装（find-civil3d.ps1）
  2. 从安装目录自动收集 6 个引用 DLL 到 C_References
  3. dotnet build + 复制产物到插件目录
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File build-plugin.ps1
.NOTES
  DLL 位置映射（AutoCAD 2025 布局）:
    accoremgd.dll / acdbmgd.dll / acmgd.dll  → <installDir>\
    AecBaseMgd.dll                           → <installDir>\ACA\
    AeccDbMgd.dll / AeccPressurePipesMgd.dll → <installDir>\C3D\
#>

param(
  [switch]$AllowBundleLocked,
  # 2026-11-06: 发布构建用。工作区有未提交的插件改动时直接失败 ——
  # 否则 buildStamp 会记成提交前的 HEAD，异机证据永远对不上（当天真踩过）。
  [switch]$RequireClean
)

$ErrorActionPreference = "Stop"
$ROOT = $PSScriptRoot
if (-not $ROOT) { $ROOT = "D:\new-acad" }
$srcDir = "$ROOT\plugin\AcBridge-v24\src"
$refsDir = "$ROOT\plugin\AcBridge-v24\C_References"

Write-Host "===== new-acad 插件编译 (P2 自动版本适配) ====="

# ---------- 1. 检测 C3D ----------
$c3d = & "$ROOT\tools\find-civil3d.ps1" | ConvertFrom-Json
# 2026-10-27: 编译插件必须要有 Civil 3D 的引用程序集（AeccDbMgd 等）——
# 纯 AutoCAD 机器只能跑已编译产物，不能在本机编译。
$hostKind = $(if ($c3d.PSObject.Properties['kind'] -and $c3d.kind) { $c3d.kind } else { 'civil3d' })
if (-not $c3d.found) {
  Write-Host "[FAIL] 未检测到 AutoCAD / Civil 3D（注册表 HKLM\SOFTWARE\Autodesk\AutoCAD 下无产品）" -ForegroundColor Red
  Write-Host "       如已安装请检查注册表，或手动放置引用 DLL 到 plugin\AcBridge-v24\C_References" -ForegroundColor Yellow
  exit 1
}
if ($hostKind -ne 'civil3d') {
  Write-Host "[FAIL] 本机只有纯 AutoCAD $($c3d.year)，没有 Civil 3D —— 无法编译（缺 AeccDbMgd 等引用程序集）" -ForegroundColor Red
  Write-Host "       纯 AutoCAD 上直接跑已编译产物即可；要编译请在装了 Civil 3D 的机器上执行。" -ForegroundColor Yellow
  exit 1
}
Write-Host "[OK] 检测到 C3D $($c3d.year) : $($c3d.productName)" -ForegroundColor Green
Write-Host "     安装目录: $($c3d.installDir)"

# ---------- 2. 收集引用 DLL ----------
$refMap = @{
  "accoremgd.dll"           = "$($c3d.installDir)accoremgd.dll"
  "AcDbMgd.dll"             = "$($c3d.installDir)acdbmgd.dll"
  "acmgd.dll"               = "$($c3d.installDir)acmgd.dll"
  "AecBaseMgd.dll"          = "$($c3d.installDir)ACA\AecBaseMgd.dll"
  "AeccDbMgd.dll"           = "$($c3d.installDir)C3D\AeccDbMgd.dll"
  "AeccPressurePipesMgd.dll" = "$($c3d.installDir)C3D\AeccPressurePipesMgd.dll"
  "acdbmgdbrep.dll"       = "$($c3d.installDir)acdbmgdbrep.dll"
}
if (-not (Test-Path $refsDir)) { New-Item -ItemType Directory -Path $refsDir | Out-Null }
$missing = @()
foreach ($name in $refMap.Keys) {
  $src = $refMap[$name]
  if (Test-Path $src) {
    $needCopy = $true
    if (Test-Path "$refsDir\$name") {
      $srcTime = (Get-Item $src).LastWriteTime
      $dstTime = (Get-Item "$refsDir\$name").LastWriteTime
      $needCopy = $srcTime -gt $dstTime.AddMinutes(1)
    }
    if ($needCopy) {
      Copy-Item $src "$refsDir\$name" -Force
      Write-Host "  引用更新: $name"
    }
  } else {
    $missing += "$name"
  }
}
if ($missing.Count -gt 0) {
  Write-Host "[WARN] 缺少引用 DLL（编译将失败，需手动补齐）: $($missing -join ', ')" -ForegroundColor Yellow
  Write-Host "       来源版本: $($c3d.year) @ $($c3d.installDir)" -ForegroundColor Yellow
}

# ---------- 3. 编译 ----------
Push-Location $srcDir
try {
  # 2026-09-11: dotnet 会往 stderr 写告警/进度；$ErrorActionPreference=Stop 下 2>&1 会把原生 stderr 当停止错误（NativeCommandError）→ 临时放宽
  $prevEap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  # 2026-10-20 audit: build stamp - let getCivil3DHealth answer "which build am I running"
  $gitSha = "nogit"
  try { $gitSha = (& git -C $ROOT rev-parse --short HEAD 2>$null) } catch { $gitSha = "nogit" }
  if (-not $gitSha) { $gitSha = "nogit" }
  # 2026-11-06: 脏工作区检测。buildStamp 只记录 HEAD；工作区有未提交的 plugin/ 改动时，
  # DLL 实际含新代码但 stamp 指向旧 commit → 异机证据 check-host-evidence 会判 "plugin/ 变了"。
  # 当天真实踩过（15:27 修完按钮位置没提交就编译，异机证据白跑一轮）。
  $dirtyPlugin = @()
  try {
    $st = (& git -C $ROOT status --porcelain 2>$null)
    if ($st) { $dirtyPlugin = @($st | Where-Object { $_ -match '^\s*\S+\s+(plugin/|build-plugin)' }) }
  } catch { }
  if ($dirtyPlugin.Count -gt 0) {
    Write-Host ""
    Write-Host "[WARN] 工作区有未提交的插件改动 —— 这样构建的 DLL 在异机取证时会对不上:" -ForegroundColor Yellow
    $dirtyPlugin | ForEach-Object { Write-Host ("       " + $_) -ForegroundColor Yellow }
    Write-Host "       buildStamp 记的是提交前 HEAD，而 DLL 里是新代码。" -ForegroundColor Yellow
    Write-Host "       要发布请先提交（或用 -RequireClean 让它直接失败）。" -ForegroundColor Yellow
    Write-Host ""
    if ($RequireClean) { Write-Host "[FAIL] -RequireClean: 工作区不干净，拒绝构建" -ForegroundColor Red; exit 1 }
  }
  $buildStamp = "$gitSha-" + (Get-Date -Format "yyyyMMdd-HHmmss")
  Write-Host "[INFO] build stamp: $buildStamp"
  try { dotnet build -c Release -p:InformationalVersion=$buildStamp 2>&1 | Write-Host } finally { $ErrorActionPreference = $prevEap }
  if ($LASTEXITCODE -ne 0) {
    Write-Host "[FAIL] 编译失败，见上方错误" -ForegroundColor Red
    exit 1
  }
  # P4 防回归（2026-08-25）: 描述参数一致性校验，严重 > 0 则 FAIL（放复制前, 不受 DLL 锁影响）
  $node = if (Test-Path "$ROOT\node.exe") { "$ROOT\node.exe" } else { "node" }
  & $node "$ROOT\tools\scan-desc-check.js" --fail-on-severe
  if ($LASTEXITCODE -ne 0) {
    Write-Host "[FAIL] 描述参数一致性校验未过，请修复 CommandDispatcher.cs 描述后重新编译" -ForegroundColor Red
    exit 1
  }
  Copy-Item "bin\Release\net8.0-windows\Civil3DMcpPlugin.dll" "..\Civil3DMcpPlugin.dll" -Force
  Copy-Item "bin\Release\net8.0-windows\Civil3DMcpPlugin.deps.json" "..\" -Force -ErrorAction SilentlyContinue
  Copy-Item "bin\Release\net8.0-windows\Civil3DMcpPlugin.runtimeconfig.json" "..\" -Force -ErrorAction SilentlyContinue
  # 2026-10-11: ship NuGet/runtime dependencies too (e.g. System.Management for the enc
  # license layer). Autodesk refs are Private=False so they never land in bin\Release.
  Get-ChildItem "bin\Release\net8.0-windows\*.dll" -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -ne 'Civil3DMcpPlugin.dll' } |
    ForEach-Object { Copy-Item $_.FullName "..\" -Force }
  if (Test-Path "bin\Release\net8.0-windows\runtimes") { Copy-Item "bin\Release\net8.0-windows\runtimes" "..\" -Recurse -Force }
  # 2026-09-22: 同步到 Autoloader bundle —— C3D 实际 NETLOAD 的是这份（漏了会出现"新方法不生效"）
  $bundleWin = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\new-acad.bundle\Contents\Windows"
  if (Test-Path $bundleWin) {
    $bTarget = Join-Path $bundleWin "Civil3DMcpPlugin.dll"
    try {
      Copy-Item $bTarget "$bTarget.bak" -Force -ErrorAction SilentlyContinue
      Copy-Item "..\Civil3DMcpPlugin.dll" $bTarget -Force
      Copy-Item "..\Civil3DMcpPlugin.deps.json" $bundleWin -Force -ErrorAction SilentlyContinue
      # deps + runtimeconfig + NuGet/runtime deps (2026-10-11)
      if (Test-Path "..\Civil3DMcpPlugin.runtimeconfig.json") { Copy-Item "..\Civil3DMcpPlugin.runtimeconfig.json" $bundleWin -Force -ErrorAction SilentlyContinue }
      Get-ChildItem "..\*.dll" -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne 'Civil3DMcpPlugin.dll' } |
        ForEach-Object { Copy-Item $_.FullName $bundleWin -Force -ErrorAction SilentlyContinue }
      if (Test-Path "..\runtimes") { Copy-Item "..\runtimes" $bundleWin -Recurse -Force -ErrorAction SilentlyContinue }
      # 2026-12-16: also refresh the user guide + PackageContents. Only the DLL used to be synced,
      #   so the palette manual stayed at v1.18.1 while the plugin was already 1.20.x.
      $bundleContents = Split-Path $bundleWin -Parent
      $bundleRoot = Split-Path $bundleContents -Parent
      $manualSrc = Join-Path $ROOT "使用手册.html"
      if (Test-Path $manualSrc) {
        Copy-Item $manualSrc (Join-Path $bundleContents "使用手册.html") -Force -ErrorAction SilentlyContinue
        $helpDir = Join-Path $bundleContents "Help"
        if (Test-Path $helpDir) { Copy-Item $manualSrc (Join-Path $helpDir "index.html") -Force -ErrorAction SilentlyContinue }
      }
      $pcSrc = Join-Path $ROOT "tools\bundle\PackageContents.xml"
      if (Test-Path $pcSrc) { Copy-Item $pcSrc (Join-Path $bundleRoot "PackageContents.xml") -Force -ErrorAction SilentlyContinue }
      Write-Host "[OK] copied to autoloader bundle: $bundleWin" -ForegroundColor Green
    } catch {
      Write-Host "[WARN] bundle sync failed (C3D still running?): $($_.Exception.Message)" -ForegroundColor Yellow
    }

    # 2026-10-20 audit: Copy-Item throws on a locked DLL, so the try above can fail quietly
    # while the old script still printed [OK]. Verify by hash AFTER try/catch, or fail loudly.
    $srcHash = (Get-FileHash "..\Civil3DMcpPlugin.dll" -Algorithm SHA256).Hash
    $dstHash = (Get-FileHash $bTarget -Algorithm SHA256).Hash
    if ($srcHash -ne $dstHash) {
      if ($AllowBundleLocked) {
        Write-Host "[WARN] autoloader bundle NOT updated (DLL locked by C3D)." -ForegroundColor Yellow
        Write-Host "       C3D keeps running the OLD plugin until it is closed and this script re-run." -ForegroundColor Yellow
      } else {
        Write-Host "[FAIL] autoloader bundle NOT updated: $bTarget" -ForegroundColor Red
        Write-Host "       Close C3D and re-run, or pass -AllowBundleLocked to accept the old plugin." -ForegroundColor Red
        exit 1
      }
    } else {
      Write-Host ("[OK] autoloader bundle verified (sha256 " + $srcHash.Substring(0,12) + ")") -ForegroundColor Green
    }
  }
  # 2026-10-20 audit: file updated != process loaded it - just ask the process
  $stampTool = Join-Path $ROOT "tools\running-stamp.js"
  if (Test-Path $stampTool) { & $node $stampTool --expect $buildStamp 2>&1 | Write-Host }

  $size = (Get-Item "..\Civil3DMcpPlugin.dll").Length
  Write-Host "[OK] 编译成功，DLL 已更新 ($size 字节) — 针对 C3D $($c3d.year)" -ForegroundColor Green
  Write-Host "     提示: C3D 开着时 DLL 被锁，需关 C3D 才能替换" -ForegroundColor Yellow
} finally {
  Pop-Location
}
