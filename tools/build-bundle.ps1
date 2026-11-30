# build-bundle.ps1 - assemble the Autodesk Autoloader .bundle for the store build
# Layout (matches PluginRuntime.ProjectRoot(): DLL parent's parent == bundle Contents\):
#   new-acad.bundle\PackageContents.xml
#   new-acad.bundle\Contents\Windows\   <- plugin DLL (+deps.json, runtimeconfig.json)
#   new-acad.bundle\Contents\Help\      <- user guide (index.html) + icon
#   new-acad.bundle\Contents\           <- node.exe, server\, knowledge\, tools\, config.json
# Usage: powershell -File build-bundle.ps1 [-Root <release repo>] [-Out <bundle dir>]
param(
  [string]$Root = "D:\new-acad-release",
  [string]$Out  = "D:\new-acad-release\dist-bundle"
)
$ErrorActionPreference = 'Stop'
$dist = Join-Path $Root 'dist'
if (-not (Test-Path $dist)) { throw "dist not found: $dist (run build-dist.ps1 first)" }
$bundle = Join-Path $Out 'new-acad.bundle'
# 2026-11-30: the user guide must match the version being packaged.
# It used to be copied with "Get-ChildItem $dist -Filter *.html | Select -First 1", so a stale
# dist silently shipped an old manual -- v1.18.1 bundles carried the v1.15.0 guide and nobody
# noticed until a user opened it. Fail fast here instead of shipping a wrong manual.
$pkgPath = Join-Path $Root 'package.json'
if (-not (Test-Path $pkgPath)) { throw "package.json not found: $pkgPath" }
$pkgVersion = ([regex]::Match([System.IO.File]::ReadAllText($pkgPath), '"version"\s*:\s*"([^"]+)"')).Groups[1].Value
if (-not $pkgVersion) { throw "cannot read version from $pkgPath" }
$guide = Get-ChildItem (Join-Path $Root 'dist') -Filter *.html -File | Select-Object -First 1
if ($guide) {
  $guideText = [System.IO.File]::ReadAllText($guide.FullName)
  $guideVers = @([regex]::Matches($guideText, 'new-acad-setup-v?([0-9]+\.[0-9]+\.[0-9]+)\.exe') | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)
  if ($guideVers.Count -eq 0) { throw ("user guide has no install-package version reference: " + $guide.Name) }
  if (($guideVers -join ',') -ne $pkgVersion) {
    throw ("user guide version mismatch: " + $guide.Name + " says " + ($guideVers -join ',') + " / package.json says " + $pkgVersion + " -- rebuild dist first (build-dist.ps1)")
  }
  Write-Host ("[0/5] guide version OK (" + $pkgVersion + ") <- " + $guide.Name)
}

$contents = Join-Path $bundle 'Contents'

Write-Host "[1/5] clean $Out"
if (Test-Path $Out) { Remove-Item $Out -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $contents 'Windows'), (Join-Path $contents 'Help') | Out-Null

Write-Host "[2/5] Contents\Windows  <- plugin DLL"
Get-ChildItem (Join-Path $dist 'plugin\AcBridge-v24') -File | Where-Object { $_.Extension -in @('.dll','.json') } | ForEach-Object {
  Copy-Item $_.FullName (Join-Path $contents 'Windows') -Force
}

Write-Host "[3/5] Contents\  <- node.exe + server + knowledge + tools + config"
Copy-Item (Join-Path $dist 'node.exe') $contents -Force
foreach ($d in @('server','knowledge','tools','user-knowledge','i18n')) {
  $src = Join-Path $dist $d
  if (Test-Path $src) { Copy-Item $src $contents -Recurse -Force }
}
Copy-Item (Join-Path $dist 'config.json') $contents -Force
Copy-Item (Join-Path $dist 'workflow-guide.md') (Join-Path $contents 'Help') -Force

Write-Host "[4/5] Contents\Help <- user guide + icon + readme"
$manual = Get-ChildItem $dist -Filter *.html -File | Select-Object -First 1
if ($manual) { Copy-Item $manual.FullName (Join-Path $contents 'Help\index.html') -Force ; Write-Host ("      guide <- " + $manual.Name) }
else { Write-Host "      WARN: user guide not found, writing a stub" ; '<html><body>new-acad - see https://github.com/Jjo37/new-acad</body></html>' | Set-Content (Join-Path $contents 'Help\index.html') -Encoding UTF8 }
$readmeTxt = Join-Path $dist 'README.txt'
if (Test-Path $readmeTxt) { Copy-Item $readmeTxt (Join-Path $contents 'Help\README.txt') -Force }
$icon = Join-Path (Split-Path $PSScriptRoot -Parent) 'tools\public-templates\icon.ico'
if (Test-Path $icon) { Copy-Item $icon (Join-Path $contents 'Help\icon.ico') -Force } else { Write-Host "      NOTE: no icon.ico (optional)" }

Write-Host "[5/5] PackageContents.xml"
$pcSrc = Join-Path (Split-Path $PSScriptRoot -Parent) 'tools\bundle\PackageContents.xml'
if (-not (Test-Path $pcSrc)) { throw "PackageContents.xml source not found: $pcSrc" }
Copy-Item $pcSrc (Join-Path $bundle 'PackageContents.xml') -Force
# 2026-09-28: AppVersion/Version 从根部 package.json 注入（模板长期停在 1.6.2，商店元数据因此错版）
$pcVer = try { ([System.IO.File]::ReadAllText((Join-Path $Root "package.json"), [System.Text.Encoding]::UTF8) | ConvertFrom-Json).version } catch { "0.0.0" }
if ($pcVer) {
  $pcPath = Join-Path $bundle "PackageContents.xml"
  # 2026-11-11: 用 .NET UTF8 读写（PS5.1 的 Get-Content/Set-Content 会把 UTF-8 中文读成 GBK 再写成 BOM+乱码）
# 且只改 AppVersion 与缩进行首的 Version=，绝不碰 <?xml version=?> 和 SchemaVersion（曾把 SchemaVersion 改成 1.15.0 导致 Autoloader 拒载）
$pcTxt = [System.IO.File]::ReadAllText($pcPath, [System.Text.Encoding]::UTF8)
$pcTxt = [regex]::Replace($pcTxt, 'AppVersion="[^"]*"', 'AppVersion="' + $pcVer + '"')
$pcTxt = [regex]::Replace($pcTxt, '(?m)^(\s+)Version="[^"]*"', '${1}Version="' + $pcVer + '"')
[System.IO.File]::WriteAllText($pcPath, $pcTxt, (New-Object System.Text.UTF8Encoding $false))
  Write-Host "[5/5] PackageContents.xml version -> $pcVer"
}
$storeReadme = Join-Path (Split-Path $PSScriptRoot -Parent) 'tools\bundle\INSTALL-README.txt'
if (Test-Path $storeReadme) { Copy-Item $storeReadme (Join-Path $bundle 'README-FIRST.txt') -Force ; Copy-Item $storeReadme (Join-Path $contents 'Help\INSTALL-README.txt') -Force }

# report
function Size($p) { $s = (Get-ChildItem $p -Recurse -File | Measure-Object Length -Sum).Sum; $n = (Get-ChildItem $p -Recurse -File | Measure-Object).Count; "{0:N1} MB / {1} files" -f ($s/1MB), $n }
Write-Host ""
Write-Host ("bundle : " + $bundle)
Write-Host ("total  : " + (Size $bundle))
Write-Host ("Windows: " + (Size (Join-Path $contents 'Windows')))
Write-Host ("server : " + (Size (Join-Path $contents 'server')))
Write-Host ("Help   : " + (Size (Join-Path $contents 'Help')))
Write-Host ("node   : " + [math]::Round((Get-Item (Join-Path $contents 'node.exe')).Length/1MB,1) + " MB")
# sanity checks
$dll = Join-Path $contents 'Windows\Civil3DMcpPlugin.dll'
if (-not (Test-Path $dll)) { throw "DLL missing in Contents\Windows" }
$relay = Join-Path $contents 'server\panel-relay.js'
if (-not (Test-Path $relay)) { throw "server\panel-relay.js missing (ProjectRoot would not resolve)" }
Write-Host "[OK] layout sanity checks passed"

# produce the submission artifact (zip of the .bundle folder)
Write-Host "[6/6] zip"
$zipPath = Join-Path $Out 'new-acad.bundle.zip'
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path $bundle -DestinationPath $zipPath -CompressionLevel Optimal
Write-Host ("  zip: " + $zipPath + "  " + [math]::Round((Get-Item $zipPath).Length/1MB,1) + " MB")
