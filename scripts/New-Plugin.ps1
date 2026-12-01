#requires -Version 5.1
<#
.SYNOPSIS
    在 SnapFind.Plugin 仓库中一键生成符合标准目录层级的插件工程骨架。

.EXAMPLE
    pwsh -NoProfile -File .\scripts\New-Plugin.ps1 -Name WordCount -DisplayNameZh "字数统计" -DisplayNameEn "Word Count"
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Name,
    [string]$DisplayNameZh = "",
    [string]$DisplayNameEn = "",
    [string]$DescriptionZh = "示例插件：在此补充功能说明。",
    [string]$DescriptionEn = "Sample plugin: describe what this plugin does.",
    [switch]$NoTests
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$templateDir = Join-Path $repoRoot "templates\plugin-starter"
if (-not (Test-Path -LiteralPath $templateDir)) {
    throw "未找到模板目录：$templateDir"
}

$shortName = ($Name.Trim() -replace '^SnapFind\.Plugin\.', '' -replace '[^A-Za-z0-9]', '')
if (-not $shortName) {
    throw "Name 参数缺少有效英文字母或数字：$Name"
}
$shortName = $shortName.Substring(0, 1).ToUpperInvariant() + $shortName.Substring(1)

$pluginId = "SnapFind.Plugin.$shortName"
$className = "${shortName}Plugin"
if (-not $DisplayNameZh) { $DisplayNameZh = $shortName }
if (-not $DisplayNameEn) { $DisplayNameEn = $shortName }

$targetDir = Join-Path $repoRoot $pluginId
if (Test-Path -LiteralPath $targetDir) {
    $existing = Get-ChildItem -LiteralPath $targetDir -Force -ErrorAction SilentlyContinue
    if ($existing) {
        throw "目标目录已存在且非空，拒绝覆盖：$targetDir"
    }
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$replacements = @{
    "__PLUGIN_ID__"  = $pluginId
    "__CLASS_NAME__" = $className
    "__NAME_ZH__"    = $DisplayNameZh
    "__NAME_EN__"    = $DisplayNameEn
    "__DESC_ZH__"    = $DescriptionZh
    "__DESC_EN__"    = $DescriptionEn
}

Get-ChildItem -LiteralPath $templateDir -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($templateDir.Length).TrimStart('\', '/')
    if ($NoTests -and ($rel -like "tests\*" -or $rel -like "tests/*")) {
        return
    }

    foreach ($k in $replacements.Keys) {
        $rel = $rel.Replace($k, $replacements[$k])
    }

    $destPath = Join-Path $targetDir $rel
    $destParent = Split-Path -Parent $destPath
    if (-not (Test-Path -LiteralPath $destParent)) {
        New-Item -ItemType Directory -Path $destParent -Force | Out-Null
    }

    $content = [System.IO.File]::ReadAllText($_.FullName, [System.Text.Encoding]::UTF8)
    foreach ($k in $replacements.Keys) {
        $content = $content.Replace($k, $replacements[$k])
    }
    [System.IO.File]::WriteAllText($destPath, $content, $utf8NoBom)
}

Write-Host "[OK] 已创建标准插件工程：$targetDir" -ForegroundColor Green
Write-Host "  - 运行测试：dotnet test .\$pluginId\tests\$pluginId.Tests.csproj"
Write-Host "  - 编译打包：pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\$pluginId"
