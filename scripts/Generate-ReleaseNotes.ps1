param(
    [string]$RepoRoot = ".",
    [string]$OutputPath = "release-notes.md",
    [string]$RepoUrl = "https://github.com/Loecedas/SnapFind.Plugin",
    [string]$Branch = "main",
    [string]$UpdatedPlugins = ""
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

$updatedList = @($UpdatedPlugins -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
if ($updatedList.Count -gt 0) {
    $updatedLabels = foreach ($dirName in $updatedList) {
        $matched = $manifests | Where-Object { $_.Dir -eq $dirName } | Select-Object -First 1
        if ($matched) {
            "**$($matched.Manifest.name)** (``v$($matched.Manifest.version)``)"
        }
    }
    $updatedLabels = @($updatedLabels | Where-Object { $_ })
    if ($updatedLabels.Count -gt 0) {
        $lines.Add("> **本次更新**：" + ($updatedLabels -join "、"))
        $lines.Add("")
    }
}

foreach ($item in $manifests) {
    $m = $item.Manifest
    $docUrl = "$baseUrl/blob/$Branch/$($item.Dir)/README.md"
    $desc = if ($m.description) { ($m.description -replace '\r?\n', ' ').Trim() } else { "" }
    $suffix = if ($desc) { " — $desc" } else { "" }
    $lines.Add("- [**$($m.name)**]($docUrl) ``v$($m.version)``$suffix")
}

$lines.Add("")
$lines.Add("在下方 **Assets** 下载对应插件 ``.zip`` 后，打开 **SnapFind → 扩展插件 → 导入扩展插件** 选择导入即可。")
$lines.Add("")

$content = ($lines -join "`n").TrimEnd() + "`n"
Set-Content -LiteralPath $OutputPath -Value $content -Encoding UTF8 -NoNewline
Write-Host "[OK] 已生成 Release 说明：$OutputPath（共 $($manifests.Count) 个插件）" -ForegroundColor Green
