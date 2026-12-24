# Hank 卸载预清理（Inno Setup [UninstallRun] 调用，静默）
# 停 relay/MCP 进程 + 删开机自启计划任务 + 还原 C3D 自动加载（Hank.lsp/acad.lsp）
#
# 2026-11-24: 加 -Hosts 参数
#   （无参数）= 原有全量清理（Inno 卸载走这条路）
#   -Hosts "1,3" = 只摘掉这几个宿主的接线，relay / 计划任务 / 安装目录一律不动
#   -CleanUserData = 全量卸载时额外清除 config.json、exchange、server/memory、user-knowledge、日志；
#                    默认保留这些用户数据，供重装/恢复使用。
#
# 2026-12-06（Bro 实测两个事故）:
#   1) 旧版 Autoloader bundle 里装着用户项目（面板/relay 的 root 就是那个 bundle 的 Contents）。
#      旧实现无条件 Remove-Item -Recurse 整个 bundle → 项目文件夹、config、AI 记忆一起没了。
#      现在：默认只摘自动加载（改名 PackageContents.xml），带数据的 bundle 一律保留；
#      只有用户明确选「彻底清除」(-CleanUserData) 才真删。
#   2) BMO-Relay-Watchdog 计划任务会在我停掉 relay 之后 10 秒内把它拉起来，
#      文件被占用 → Inno 删不干净。现在第一步就注销所有相关计划任务。
param([string]$Hosts = "", [switch]$CleanUserData)

$ErrorActionPreference = "SilentlyContinue"
$ROOT = $PSScriptRoot
if (-not $ROOT) { $ROOT = Split-Path -Parent $MyInvocation.MyCommand.Path }

# host-wiring.ps1 提供 Get-HankHosts / Resolve-HostSelection / Remove-HostWiring（单一真相）
$script:HankRoot = $ROOT
. (Join-Path $ROOT "tools\host-wiring.ps1")
function Ok { param($m) Write-Host $m }
function Wn { param($m) Write-Host $m }

$fullUninstall = [string]::IsNullOrWhiteSpace($Hosts)
$allHosts = @(Get-HankHosts -Root $ROOT)
$selected = if ($fullUninstall) { $allHosts } else { @(Resolve-HostSelection -AllHosts $allHosts -Selection $Hosts) }

# ---------------------------------------------------------------------------
# 工具函数
# ---------------------------------------------------------------------------

# bundle 里是否有用户数据：项目文件 / 真配置（带 apiKey）/ AI 记忆。
# 只有空壳 bundle（安装后从没用过）才允许直接删。
function Test-HasUserData([string]$bundle) {
  foreach ($proj in @((Join-Path $bundle "Contents\exchange\projects"), (Join-Path $bundle "exchange\projects"))) {
    if (Test-Path -LiteralPath $proj) {
      $f = Get-ChildItem -LiteralPath $proj -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1
      if ($f) { return $true }
    }
  }
  foreach ($cfg in @((Join-Path $bundle "Contents\config.json"), (Join-Path $bundle "config.json"))) {
    if (Test-Path -LiteralPath $cfg) {
      try {
        $j = Get-Content -LiteralPath $cfg -Raw -ErrorAction Stop | ConvertFrom-Json
        if ($j.apiKey -or $j.apiKeyRef -or ($j.provider -and $j.apiKey)) { return $true }
      } catch { }
    }
  }
  foreach ($mem in @(
      (Join-Path $bundle "Contents\server\memory\agent-memory.md"),
      (Join-Path $bundle "Contents\server\memory\entries.jsonl"),
      (Join-Path $bundle "server\memory\agent-memory.md"),
      (Join-Path $bundle "server\memory\entries.jsonl"))) {
    if ((Test-Path -LiteralPath $mem) -and ((Get-Item -LiteralPath $mem).Length -gt 0)) { return $true }
  }
  # 2026-12-10: 用户知识库同样是用户数据。只放了规范、没建过项目的人，
  # 不能被判成“空壳 bundle”而整目录删掉（user-knowledge 里可能有他多年攒的规范）。
  foreach ($kb in @((Join-Path $bundle "Contents\user-knowledge"), (Join-Path $bundle "user-knowledge"))) {
    if (Test-Path -LiteralPath $kb) {
      $f = Get-ChildItem -LiteralPath $kb -Recurse -File -ErrorAction SilentlyContinue |
           Where-Object { $_.Name -ne "_README.md" -and $_.Length -gt 0 } | Select-Object -First 1
      if ($f) { return $true }
    }
  }
  return $false
}

# 阻止 AutoCAD 从 bundle 自动加载，但保留里面的用户数据
function Disable-BundleAutoload([string]$bundle) {
  $pc = Join-Path $bundle "PackageContents.xml"
  if (Test-Path -LiteralPath $pc) {
    $tag = Get-Date -Format "yyyyMMdd-HHmmss"
    try {
      Rename-Item -LiteralPath $pc -NewName ("PackageContents.xml.disabled-uninstall-" + $tag) -ErrorAction Stop
      Ok ("autoload disabled (data kept): " + $pc)
    } catch { Wn ("autoload disable failed: " + $pc + " -> " + $_) }
  }
  Ok ("user data preserved: " + $bundle)
}

# 删掉 TRUSTEDPATHS 里指向本程序/这些 bundle 的条目（卸载后不该再信任旧 DLL 目录）
function Remove-StaleTrustedPaths([string[]]$rootsToDrop) {
  $needles = @()
  foreach ($r in $rootsToDrop) {
    if ([string]::IsNullOrWhiteSpace($r)) { continue }
    $needles += ([IO.Path]::GetFullPath($r).TrimEnd('\'))
  }
  if ($needles.Count -eq 0) { return }
  $touched = 0
  foreach ($hive in @("HKCU:\Software\Autodesk\AutoCAD", "HKLM:\SOFTWARE\Autodesk\AutoCAD")) {
    foreach ($rName in @(Get-ChildItem $hive -ErrorAction SilentlyContinue)) {
      foreach ($prof in @(Get-ChildItem (Join-Path $rName.PSPath "ACAD-*\Profiles\*") -ErrorAction SilentlyContinue)) {
        $varKey = Join-Path $prof.PSPath "Variables"
        $cur = (Get-ItemProperty $varKey -Name TRUSTEDPATHS -ErrorAction SilentlyContinue).TRUSTEDPATHS
        if ([string]::IsNullOrWhiteSpace($cur)) { continue }
        $parts = @($cur.Split(';') | Where-Object { $_.Trim() -ne '' })
        $keep = @($parts | Where-Object {
            $p = $_.Trim().TrimEnd('\')
            $drop = $false
            foreach ($n in $needles) {
              if ($p.StartsWith($n, [StringComparison]::OrdinalIgnoreCase)) { $drop = $true; break }
            }
            -not $drop
          })
        if ($keep.Count -ne $parts.Count) {
          Set-ItemProperty $varKey -Name TRUSTEDPATHS -Value (($keep -join ';') + ';') -ErrorAction SilentlyContinue
          $touched++
        }
      }
    }
  }
  if ($touched -gt 0) { Ok ("TRUSTEDPATHS cleaned in " + $touched + " profile(s)") }
}

# ---------------------------------------------------------------------------
# 全量卸载
# ---------------------------------------------------------------------------
$removedBundles = @()
$keptBundles = @()

if ($fullUninstall) {
  $rootFull = [IO.Path]::GetFullPath($ROOT).TrimEnd('\')

  # 0a. 先注销计划任务：watchdog 会在 relay 被杀后 10s 内把它拉起来，导致文件占用删不掉。
  $tasks = @()
  try { $tasks = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match '^AcBridge-|Relay-Watchdog|^(new-acad|Hank)' }) } catch { }
  foreach ($t in $tasks) {
    try { Unregister-ScheduledTask -TaskName $t.TaskName -Confirm:$false -ErrorAction Stop; Ok ("scheduled task removed: " + $t.TaskName) } catch { Wn ("scheduled task remove failed: " + $t.TaskName) }
  }
  if ($tasks.Count -eq 0) {
    foreach ($tn in @("AcBridge-Relay", "BMO-Relay-Watchdog")) {
      schtasks /Delete /TN $tn /F 2>$null | Out-Null
    }
  }

  # 0b. 收集 bundle 目录（含旧版/预览版/改名后的）。带用户数据的按“保留数据、只摘自动加载”处理。
  $pluginRoots = @(
    (Join-Path $env:APPDATA "Autodesk\ApplicationPlugins"),
    (Join-Path $env:LOCALAPPDATA "Autodesk\ApplicationPlugins")
  )
  $bundleNames = @(
    "Hank.bundle",
    "Hank.bundle.disabled-by-net10-preview",
    "hank-net10.bundle",
    "hank-net10.bundle.disabled-by-net10-preview",
    # 2026-12-21: bundle folder names from before the product was renamed to Hank
    "new-acad.bundle",
    "new-acad.bundle.disabled-by-net10-preview",
    "new-acad-net10.bundle",
    "new-acad-net10.bundle.disabled-by-net10-preview")
  foreach ($base in $pluginRoots) {
    foreach ($name in $bundleNames) {
      $b = Join-Path $base $name
      if (-not (Test-Path -LiteralPath $b)) { continue }
      if ($CleanUserData) {
        Remove-Item -LiteralPath $b -Recurse -Force -ErrorAction SilentlyContinue
        if (-not (Test-Path -LiteralPath $b)) { $removedBundles += $b; Ok ("legacy plugin removed (clean data): " + $b) }
        else { Wn ("legacy plugin remove failed (files in use?): " + $b) }
      } elseif (Test-HasUserData $b) {
        Disable-BundleAutoload $b
        $keptBundles += $b
      } else {
        Remove-Item -LiteralPath $b -Recurse -Force -ErrorAction SilentlyContinue
        if (-not (Test-Path -LiteralPath $b)) { $removedBundles += $b; Ok ("legacy plugin removed: " + $b) }
        else { Wn ("legacy plugin remove failed (files in use?): " + $b) }
      }
    }
  }

  # 1. 只停本安装目录 / 本次处理过的 bundle 自己的 node（relay / MCP / launcher）。
  #    不按命令行全局匹配，避免误杀别的副本。
  $ownedRoots = @($rootFull) + @($removedBundles + $keptBundles)
  function Get-OwnedNode {
    Get-CimInstance Win32_Process -Filter "Name='node.exe'" | Where-Object {
      $exe = [string]$_.ExecutablePath
      $cmd = [string]$_.CommandLine
      foreach ($r in $ownedRoots) {
        if ($exe -and $exe.StartsWith($r + '\', [StringComparison]::OrdinalIgnoreCase)) { return $true }
        if ($cmd -and $cmd.IndexOf($r, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
      }
      return $false
    }
  }
  foreach ($proc in @(Get-OwnedNode)) {
    Stop-Process -Id ([int]$proc.ProcessId) -Force -ErrorAction SilentlyContinue
    Write-Host ("stopped owned process: PID " + $proc.ProcessId)
  }
  for ($i = 0; $i -lt 20; $i++) {
    if (@(Get-OwnedNode).Count -eq 0) { break }
    Start-Sleep -Milliseconds 250
  }

  # 2.5 用户选“彻底清除”时才删除配置、项目缓存与 AI 记忆。
  #     默认保留：卸载程序不应该替用户决定 config.json（含 API Key）和项目数据的去留。
  if ($CleanUserData) {
    $userData = @(
      (Join-Path $ROOT "exchange"),
      (Join-Path $ROOT "server\memory"),
      (Join-Path $ROOT "user-knowledge"),
      (Join-Path $ROOT "config.json"),
      (Join-Path $ROOT "config.json.bak"),
      (Join-Path $ROOT "server\relay-inbox.json"),
      (Join-Path $ROOT "server\relay.log"),
      (Join-Path $ROOT "server\relay-launcher.log"),
      (Join-Path $ROOT "server\.relay-runtime.json")
    )
    foreach ($p in $userData) {
      if (Test-Path -LiteralPath $p) {
        Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host ("user data removed: " + $p)
      }
    }
    Get-ChildItem (Join-Path $ROOT "server") -Filter "*.lock" -File -ErrorAction SilentlyContinue |
      Remove-Item -Force -ErrorAction SilentlyContinue
  } else {
    Write-Host "user data preserved (config.json / exchange / server\memory)"
  }

  # 2.6 程序日志/运行态不是用户项目文件：全量卸载总是清掉，避免残留源。
  $runtime = @(
    (Join-Path $ROOT "server\relay-inbox.json"),
    (Join-Path $ROOT "server\relay.log"),
    (Join-Path $ROOT "server\relay-launcher.log"),
    (Join-Path $ROOT "server\.relay-runtime.json"),
    (Join-Path $ROOT "server\start-relay-hidden.vbs")
  )
  foreach ($p in $runtime) {
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue }
  }
  Get-ChildItem (Join-Path $ROOT "server") -Filter "*.lock" -File -ErrorAction SilentlyContinue |
    Remove-Item -Force -ErrorAction SilentlyContinue
  # 插件自身日志/缓存（不在安装目录里，Inno 够不到）。
  $pluginState = Join-Path $env:LOCALAPPDATA "Civil3DMcpPlugin"
  if (Test-Path -LiteralPath $pluginState) {
    Remove-Item -LiteralPath $pluginState -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host ("plugin logs removed: " + $pluginState)
  }
  # 安装器写入的根目录环境变量：指向本安装目录、或指向已不存在的目录（测试残留）→ 清掉。
  foreach ($scope in @("User", "Machine")) {
    $v = [Environment]::GetEnvironmentVariable("CIVIL3D_ROOT", $scope)
    if ($v) {
      $vv = $v.Trim().TrimEnd('\')
      $stale = -not (Test-Path -LiteralPath $vv)
      if ($vv -ieq $rootFull -or $stale) {
        [Environment]::SetEnvironmentVariable("CIVIL3D_ROOT", $null, $scope)
        Write-Host ("CIVIL3D_ROOT cleared (" + $scope + "): " + $v)
      }
    }
  }
}

# 3. 逐宿主摘接线（Applications 注册 + Hank.lsp + acad.lsp 加载行）
foreach ($h in $selected) {
  if (-not $h.productKey) { continue }
  Remove-HostWiring $h | Out-Null
  Write-Host ("host wiring removed: " + $h.rName + " " + $h.productKey + " [" + $h.productName + "]")
}

if ($fullUninstall) {
  # 4. 清掉 TRUSTEDPATHS 里指向本安装目录 / 已处理 bundle 的条目
  Remove-StaleTrustedPaths (@($ROOT) + @($removedBundles) + @($keptBundles))

  # 5. 自证：把仍然存在的已知残留打印出来（不骗人，也不假装清干净）
  $leftovers = @()
  foreach ($p in @(
      $ROOT,
      (Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\Hank.bundle"),
      (Join-Path $env:LOCALAPPDATA "Autodesk\ApplicationPlugins\Hank.bundle"),
      (Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\new-acad.bundle"),
      (Join-Path $env:LOCALAPPDATA "Autodesk\ApplicationPlugins\new-acad.bundle"),
      (Join-Path $env:LOCALAPPDATA "Civil3DMcpPlugin"))) {
    if (Test-Path -LiteralPath $p) { $leftovers += $p }
  }
  try {
    foreach ($t in @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match '^AcBridge-|Relay-Watchdog|^(new-acad|Hank)' })) { $leftovers += ("task:" + $t.TaskName) }
  } catch { }
  if ($leftovers.Count -eq 0) {
    Write-Host "uninstall residue check: clean"
  } else {
    Write-Host ("uninstall residue check: " + $leftovers.Count + " left -> " + ($leftovers -join " | "))
  }
}
