param([string]$Root = "")
# Called by the installer before [Files] are copied. Stops only node.exe
# processes owned by the target installation, so the bundled node.exe can be
# replaced on an upgrade. It never kills unrelated node processes.
$ErrorActionPreference = "SilentlyContinue"

if ([string]::IsNullOrWhiteSpace($Root)) { exit 0 }
$rootFull = [IO.Path]::GetFullPath($Root).TrimEnd('\')
# 2026-12-21 (product rename new-acad -> Hank): the install root moved, but every user
# artifact lives INSIDE the old root (config.json with the API key, exchange\ projects,
# server\memory AI memory, user-knowledge\). Copy them over before [Files] runs, so an
# upgrade does not look like a fresh install. Copy only: the old folder and its own
# uninstaller stay untouched until the user removes them.
$legacyRoot = Join-Path (Split-Path -Parent $rootFull) 'new-acad'
if (($legacyRoot -ne $rootFull) -and (Test-Path -LiteralPath $legacyRoot)) {
  $migrate = @('config.json', 'user-knowledge', 'exchange', 'server\memory\agent-memory.md', 'server\memory\knowledge.md')
  foreach ($rel in $migrate) {
    $src = Join-Path $legacyRoot $rel
    if (-not (Test-Path -LiteralPath $src)) { continue }
    $dst = Join-Path $rootFull $rel
    if (Test-Path -LiteralPath $dst) { continue }   # never overwrite what the new root already has
    try {
      if ((Get-Item -LiteralPath $src).PSIsContainer) {
        New-Item -ItemType Directory -Force -Path $dst | Out-Null
        Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force -ErrorAction Stop
      } else {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
        Copy-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop
      }
      Write-Host ("migrated user data from the previous install: " + $rel)
    } catch {
      Write-Host ("user data migration failed for " + $rel + ": " + $_.Exception.Message)
    }
  }
}

if (-not (Test-Path -LiteralPath $rootFull)) { exit 0 }
$exePrefix = $rootFull + '\'

# 2026-12-06 (field report: "Show panel at startup" had no effect when installing
# over an older version): old builds autoload their DLL from an Autoloader bundle
# under ApplicationPlugins, while the new installer wires the Applications registry.
# With both in place AutoCAD loads TWO copies of the plugin; the old copy has no
# startup switch and always shows its own palette, so the checkbox in the new
# panel can never take effect. On install we disable the legacy bundle autoload
# (rename only - user data is never deleted) and stop node processes started
# from that bundle, so this version does not reuse an old relay/config path.
$pluginRoots = @(
  (Join-Path $env:APPDATA "Autodesk\ApplicationPlugins"),
  (Join-Path $env:LOCALAPPDATA "Autodesk\ApplicationPlugins")
)
$disabled = @()
foreach ($base in $pluginRoots) {
  if (-not (Test-Path -LiteralPath $base)) { continue }
  foreach ($dir in @(Get-ChildItem -LiteralPath $base -Directory -ErrorAction SilentlyContinue)) {
    $name = $dir.Name
    if ($name -notmatch '^(new-acad|Hank).*\.bundle') { continue }   # legacy + current bundle folder names
    $b = $dir.FullName
    # Never touch the bundle this install lives in (defensive; normal installs use {app}).
    if ($rootFull.StartsWith($b, [StringComparison]::OrdinalIgnoreCase)) { continue }
    $pc = Join-Path $b "PackageContents.xml"
    if (Test-Path -LiteralPath $pc) {
      $tag = Get-Date -Format "yyyyMMdd-HHmmss"
      try {
        Rename-Item -LiteralPath $pc -NewName ("PackageContents.xml.disabled-by-install-" + $tag) -ErrorAction Stop
        $disabled += $b
        Write-Host ("legacy autoload disabled (data kept): " + $b)
      } catch {
        Write-Host ("legacy autoload disable failed: " + $pc)
      }
    }
  }
}

# 2026-12-06 (second half of the same report): an OLD generated Hank.lsp also forces
# (command "_.HANK_SHOW") right after NETLOAD. Silent installs skip install.ps1, and
# host detection can miss a host, so that file can survive an upgrade and keep opening
# the palette no matter what ui.showOnStartup says. Strip just that forced call from any
# Hank.lsp we can find; the plugin itself decides visibility from the user preference.
$scanRoots = @(
  (Join-Path $env:APPDATA "Autodesk"),
  (Join-Path $env:LOCALAPPDATA "Autodesk")
)
foreach ($scan in $scanRoots) {
  if (-not (Test-Path -LiteralPath $scan)) { continue }
  foreach ($f in @(Get-ChildItem -LiteralPath $scan -Filter "Hank.lsp" -Recurse -File -Depth 6 -ErrorAction SilentlyContinue)) {
    try {
      $t = [System.IO.File]::ReadAllText($f.FullName)
      if ($t -notmatch '_\.HANK_SHOW') { continue }
      $orig = $t
      $t = [regex]::Replace($t, '(?m)^[ \t]*\(vl-catch-all-apply[ \t]*\r?\n[ \t]*\(function \(lambda \(\) \(command "_\.HANK_SHOW"\)\)\)\)[ \t]*\r?\n?', '')
      $t = [regex]::Replace($t, '(?m)^.*\(command "_\.HANK_SHOW"\).*\r?\n?', '')
      if ($t -ne $orig) {
        [System.IO.File]::WriteAllText($f.FullName, $t, (New-Object System.Text.UTF8Encoding $false))
        Write-Host ("legacy forced HANK_SHOW removed: " + $f.FullName)
      }
    } catch { }
  }
}

function Get-OwnedProcesses {
  $roots = @($rootFull) + $disabled
  Get-CimInstance Win32_Process -Filter "Name='node.exe'" | Where-Object {
    $exe = [string]$_.ExecutablePath
    $cmd = [string]$_.CommandLine
    foreach ($r in $roots) {
      if ($exe -and $exe.StartsWith($r + '\', [StringComparison]::OrdinalIgnoreCase)) { return $true }
      if ($cmd -and $cmd.IndexOf($r, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    }
    return $false
  }
}

$owned = @(Get-OwnedProcesses)
foreach ($p in $owned) {
  try { Stop-Process -Id ([int]$p.ProcessId) -Force -ErrorAction Stop } catch { }
}

# Wait for file handles to be released. Keep polling because a launcher can
# briefly respawn its child while it is being stopped.
for ($i = 0; $i -lt 20; $i++) {
  if (@(Get-OwnedProcesses).Count -eq 0) { exit 0 }
  Start-Sleep -Milliseconds 250
}
exit 1
