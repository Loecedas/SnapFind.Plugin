param(
    [string]$RepoRoot = ".",
    [string]$OutputPath = "release-notes.md",
    [string]$RepoUrl = "https://github.com/Loecedas/SnapFind.Plugin",
    [string]$Branch = "main",
    [string]$UpdatedPlugins = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Fail([string]$Message) {
    Write-Host "[FAIL] $Message" -ForegroundColor Red
    exit 1
}

# 取 CHANGELOG.md 中与版本号一致的段落，段落内标题降一级以对齐插件标题
function Get-ChangelogSection {
    param([string]$Path, [string]$Version)

    if (-not (Test-Path -LiteralPath $Path)) {
        Fail "缺少 CHANGELOG.md：$Path"
    }

    $lines = @(Get-Content -LiteralPath $Path -Encoding UTF8)
    $pattern = '^##\s+\[?' + [regex]::Escape($Version) + '\]?(\s|$)'
    $start = -1
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match $pattern) { $start = $i + 1; break }
    }
    if ($start -lt 0) {
        Fail "CHANGELOG.md 缺少 v$Version 段落：$Path"
    }

    $buf = for ($i = $start; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^##\s') { break }
        $lines[$i]
    }
    $text = ($buf -join "`n").Trim()
    if (-not $text) { Fail "CHANGELOG.md 的 v$Version 段落为空：$Path" }

    return ((($text -split "`n") | ForEach-Object {
        if ($_ -match '^(#{1,5})\s') { '#' + $_ } else { $_ }
    }) -join "`n")
}

$root = (Resolve-Path -LiteralPath $RepoRoot).Path
$baseUrl = $RepoUrl.TrimEnd('/')

$plugins = Get-ChildItem -LiteralPath $root -Directory | Where-Object {
    (Test-Path (Join-Path $_.FullName "plugin.json")) -and
    (Get-ChildItem -Path $_.FullName -Filter *.csproj -File | Select-Object -First 1)
} | Sort-Object Name | ForEach-Object {
    $manifestPath = Join-Path $_.FullName "plugin.json"
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $missing = @(@('name', 'version') | Where-Object { -not $manifest.PSObject.Properties[$_] })
    if ($missing.Count -gt 0) {
        Fail "plugin.json 缺少字段 $($missing -join ', ')：$manifestPath"
    }
    $desc = $manifest.PSObject.Properties['description']
    [pscustomobject]@{
        Dir     = $_.Name
        Path    = $_.FullName
        Name    = [string]$manifest.name
        Version = [string]$manifest.version
        Desc    = if ($desc) { ("$($desc.Value)" -replace '\r?\n', ' ').Trim() } else { "" }
        DocUrl  = "$baseUrl/blob/$Branch/$($_.Name)/README.md"
        LogUrl  = "$baseUrl/blob/$Branch/$($_.Name)/CHANGELOG.md"
    }
}
if (-not $plugins) { Fail "未找到任何插件目录：$root" }

$updatedDirs = @($UpdatedPlugins -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$knownDirs = @($plugins | ForEach-Object { $_.Dir })
$unknown = @($updatedDirs | Where-Object { $knownDirs -notcontains $_ })
if ($unknown.Count -gt 0) {
    Fail "未知插件目录：$($unknown -join ', ')"
}
$updated = @($plugins | Where-Object { $updatedDirs -contains $_.Dir })

$lines = [System.Collections.Generic.List[string]]::new()

if ($updated.Count -gt 0) {
    $labels = $updated | ForEach-Object { "**$($_.Name)** (``v$($_.Version)``)" }
    $lines.Add("> **本次更新**：" + ($labels -join "、"))
    $lines.Add("")
}

$others = @($plugins | Where-Object { $updatedDirs -notcontains $_.Dir })
$notePlugins = @($updated) + @($others)

if ($notePlugins.Count -gt 0) {
    $lines.Add("## 更新内容")
    $lines.Add("")

    foreach ($item in $notePlugins) {
        $section = Get-ChangelogSection -Path (Join-Path $item.Path "CHANGELOG.md") -Version $item.Version
        $lines.Add("### [**$($item.Name)**]($($item.DocUrl)) ``v$($item.Version)``")
        $lines.Add("")
        $lines.Add($section)
        $lines.Add("")
    }
}

$lines.Add("## 插件列表")
$lines.Add("")
foreach ($item in $plugins) {
    $suffix = if ($item.Desc) { " — $($item.Desc)" } else { "" }
    $lines.Add("- [**$($item.Name)**]($($item.DocUrl)) ``v$($item.Version)``$suffix（[更新日志]($($item.LogUrl))）")
}

$lines.Add("")
$lines.Add("## 安装方式")
$lines.Add("")
$lines.Add("1. 在下方 **Assets** 下载所需插件的 ``.zip`` 安装包（可通过 ``SHA256SUMS.txt`` 校验文件完整性）；")
$lines.Add("2. 打开 **SnapFind → 扩展插件 → 导入扩展插件**，选择下载的 ``.zip`` 文件即可完成安装或升级。")
$lines.Add("")
$lines.Add("> SnapFind 插件市场会自动读取本页的 ``latest``，无需手动下载。")

Set-Content -LiteralPath $OutputPath -Value ((($lines -join "`n").TrimEnd()) + "`n") -Encoding UTF8 -NoNewline
Write-Host "[OK] 已生成：$OutputPath（插件 $($plugins.Count) 个，本次更新 $($updated.Count) 个）" -ForegroundColor Green