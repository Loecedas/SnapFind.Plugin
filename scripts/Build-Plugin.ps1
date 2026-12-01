param(
    [Parameter(Mandatory = $true)]
    [string]$ProjectDir,
    [string]$Configuration = "Release",
    [string]$ZipPath = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Fail([string]$msg) {
    Write-Host "[FAIL] $msg" -ForegroundColor Red
    exit 1
}

$projDir = (Resolve-Path -LiteralPath $ProjectDir).Path
$csproj = Get-ChildItem -LiteralPath $projDir -Filter *.csproj -File | Select-Object -First 1
if (-not $csproj) { Fail "未找到 .csproj：$projDir" }

$manifestPath = Join-Path $projDir "plugin.json"
if (-not (Test-Path -LiteralPath $manifestPath)) { Fail "未找到 plugin.json：$projDir" }

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if (-not $manifest.id) { Fail "plugin.json 缺少 id 字段" }
if (-not $manifest.version) { Fail "plugin.json 缺少 version 字段" }
if (-not $manifest.entry) { Fail "plugin.json 缺少 entry 字段" }

$entryRel = ($manifest.entry -replace '\\', '/').TrimStart('/')
$entrySubDir = Split-Path -Path $entryRel -Parent
$entryFileName = Split-Path -Path $entryRel -Leaf

$publishDir = Join-Path $projDir "dist\publish"
$stageDir = Join-Path $projDir "dist\stage"
foreach ($dir in @($publishDir, $stageDir)) {
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
}

Write-Host "==> 编译 $($csproj.Name) ($Configuration) ..." -ForegroundColor Cyan
dotnet publish $csproj.FullName -c $Configuration -o $publishDir --nologo
if ($LASTEXITCODE -ne 0) { Fail "dotnet publish 失败（退出码 $LASTEXITCODE）" }

# 剔除宿主共享契约、系统/WPF 运行库及调试符号
$strip = @(
    'SnapFind.Plugin.Abstractions.dll',
    'Microsoft.Windows.SDK.NET.dll',
    'WinRT.Runtime.dll',
    'WindowsBase.dll',
    'PresentationCore.dll',
    'PresentationFramework.dll',
    'System.Xaml.dll'
)
foreach ($name in $strip) {
    $p = Join-Path $publishDir $name
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force }
}
Get-ChildItem -LiteralPath $publishDir -Filter *.pdb -File -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item -LiteralPath $_.FullName -Force
}

$publishedEntry = Join-Path $publishDir $entryFileName
if (-not (Test-Path -LiteralPath $publishedEntry)) {
    Fail "编译产物里找不到入口程序集：$entryFileName"
}

# 将编译产物放置到 entry 声明的相对目录下（支持根目录或 bin/ 等子目录）
$targetBinDir = if ($entrySubDir) { Join-Path $stageDir $entrySubDir } else { $stageDir }
New-Item -ItemType Directory -Path $targetBinDir -Force | Out-Null
Copy-Item -Path (Join-Path $publishDir "*") -Destination $targetBinDir -Recurse -Force

# 复制 plugin.json 与 README.md 到包根目录，并写入实际 entry 的 sha256
Copy-Item -LiteralPath $manifestPath -Destination $stageDir -Force
$readmePath = Join-Path $projDir "README.md"
if (Test-Path -LiteralPath $readmePath) {
    Copy-Item -LiteralPath $readmePath -Destination $stageDir -Force
}

$stagedEntry = Join-Path $stageDir ($entryRel -replace '/', [IO.Path]::DirectorySeparatorChar)
$entryHash = (Get-FileHash -LiteralPath $stagedEntry -Algorithm SHA256).Hash
$outManifestPath = Join-Path $stageDir "plugin.json"
$rawManifest = Get-Content -LiteralPath $outManifestPath -Raw -Encoding UTF8
if ($rawManifest -match '"sha256"\s*:\s*"[^"]*"') {
    $rawManifest = [regex]::Replace($rawManifest, '"sha256"\s*:\s*"[^"]*"', '"sha256": "' + $entryHash + '"')
} else {
    $rawManifest = [regex]::Replace($rawManifest, '("entry"\s*:\s*"[^"]*")', ('$1,' + "`r`n  `"sha256`": `"" + $entryHash + "`""))
}
Set-Content -LiteralPath $outManifestPath -Value $rawManifest -Encoding UTF8 -NoNewline

if (-not $ZipPath) {
    $releasesDir = Join-Path $projDir "releases"
    New-Item -ItemType Directory -Path $releasesDir -Force | Out-Null
    $ZipPath = Join-Path $releasesDir ("$($manifest.id)_v$($manifest.version).zip")
} else {
    $zipParent = Split-Path -Path $ZipPath -Parent
    if ($zipParent -and -not (Test-Path -LiteralPath $zipParent)) {
        New-Item -ItemType Directory -Path $zipParent -Force | Out-Null
    }
}
if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }

Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal -Force

# 打包后结构自检
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
try {
    $names = @($zip.Entries | ForEach-Object { $_.FullName -replace '\\', '/' })
    if (-not ($names -contains "plugin.json")) { Fail "zip 根目录缺少 plugin.json" }
    if (-not ($names -contains $entryRel)) { Fail "zip 内缺少入口文件 $entryRel" }
    if (@($names | Where-Object { $_ -like "*SnapFind.Plugin.Abstractions.dll" }).Count -gt 0) {
        Fail "zip 中混入了 SnapFind.Plugin.Abstractions.dll"
    }
} finally {
    $zip.Dispose()
}

Write-Host "[OK] 已生成：$ZipPath (sha256: $entryHash)" -ForegroundColor Green
