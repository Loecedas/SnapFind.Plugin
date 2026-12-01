param(
    [string]$RepoRoot = ".",
    [string]$OutputPath = "release-notes.md",
    [string]$RepoUrl = "https://github.com/Loecedas/SnapFind.Plugin",
    [string]$Branch = "main",
    [string[]]$UpdatedPlugins = @()
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$root = (Resolve-Path -LiteralPath $RepoRoot).Path
$baseUrl = $RepoUrl.TrimEnd('/')
$pluginDirs = Get-ChildItem -LiteralPath $root -Directory | Where-Object {
    (Test-Path (Join-Path $_.FullName "plugin.json")) -and
    (Get-ChildItem -Path $_.FullName -Filter *.csproj -File | Select-Object -First 1)
} | Sort-Object Name

$manifests = @()
foreach ($dir in $pluginDirs) {
    $json = Get-Content -LiteralPath (Join-Path $dir.FullName "plugin.json") -Raw -Encoding UTF8 | ConvertFrom-Json
    $manifests += [pscustomobject]@{
        Dir      = $dir.Name
        Manifest = $json
    }
}

$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add("# SnapFind 官方扩展插件汇总")
$lines.Add("")
$lines.Add("本页面为 **SnapFind 扩展插件统一发布入口**。每次代码推送后由 GitHub Actions 自动增量构建并同步更新下方安装包与清单。")

if ($UpdatedPlugins.Count -gt 0) {
    $updatedLabels = foreach ($dirName in $UpdatedPlugins) {
        $matched = $manifests | Where-Object { $_.Dir -eq $dirName } | Select-Object -First 1
        if ($matched) {
            "**$($matched.Manifest.name)** (``v$($matched.Manifest.version)``)"
        }
    }
    $updatedLabels = @($updatedLabels | Where-Object { $_ })
    if ($updatedLabels.Count -gt 0) {
        $lines.Add("")
        $lines.Add("> **本次更新**：" + ($updatedLabels -join "、"))
    }
}

$lines.Add("")
$lines.Add("## 插件一览")
$lines.Add("")
$lines.Add("| 插件（点击查看详情） | 版本 | API | 简介 | 安装包 |")
$lines.Add("|---|---|---|---|---|")

foreach ($item in $manifests) {
    $m = $item.Manifest
    $zipName = "$($m.id)_v$($m.version).zip"
    $docUrl = "$baseUrl/blob/$Branch/$($item.Dir)/README.md"
    $desc = if ($m.description) { ($m.description -replace '\|', '\|' -replace '\r?\n', ' ').Trim() } else { "-" }
    $lines.Add("| [**$($m.name)**]($docUrl) | ``v$($m.version)`` | ``v$($m.apiVersion)`` | $desc | ``$zipName`` |")
}

$lines.Add("")
$lines.Add("## 安装方式")
$lines.Add("")
$lines.Add("1. 在下方 **Assets** 中下载所需插件的 ``.zip`` 安装包（可通过 ``SHA256SUMS.txt`` 校验文件完整性）；")
$lines.Add("2. 打开 **SnapFind → 扩展插件 → 导入扩展插件**，选择下载的 ``.zip`` 文件即可完成安装或升级。")
$lines.Add("")

$content = ($lines -join "`n").TrimEnd() + "`n"
Set-Content -LiteralPath $OutputPath -Value $content -Encoding UTF8 -NoNewline
Write-Host "[OK] 已生成 Release 说明：$OutputPath（共 $($manifests.Count) 个插件）" -ForegroundColor Green
