<div align="center">

# SnapFind.Plugin

**SnapFind 官方扩展插件仓库** — 包含官方插件源码、开发接口与打包发布工具

<p>
  <a href="../../releases/latest"><img src="https://img.shields.io/github/v/release/Loecedas/SnapFind.Plugin?label=Latest%20Release&color=0969da&style=flat" alt="Latest Release" /></a>
  <a href="../../actions/workflows/plugin-ci-release.yml"><img src="https://img.shields.io/github/actions/workflow/status/Loecedas/SnapFind.Plugin/plugin-ci-release.yml?label=CI%20%26%20Release&style=flat" alt="CI & Release" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11-0078d4?style=flat" alt="Platform Windows 10/11" />
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-8.0-512BD4?style=flat" alt=".NET 8.0" /></a>
</p>

[插件列表](#插件列表) · [下载与安装](#下载与安装) · [仓库结构](#仓库结构) · [构建与发布](#构建与发布) · [开发新插件](#开发新插件)

</div>

---

## 插件列表

本仓库为 [SnapFind](https://github.com/Loecedas/SnapFind) 提供官方扩展插件源码与发行包：

- **[剪贴板历史](./SnapFind.Plugin.ClipboardHistory/README.md)**（`SnapFind.Plugin.ClipboardHistory` · API `v3` · [更新日志](./SnapFind.Plugin.ClipboardHistory/CHANGELOG.md)）  
  纯本地剪贴板历史工具：记录文本、富文本、图片、链接与文件，支持按需图片 OCR、自动粘贴及应用黑名单过滤。

- **[二维码与条码](./SnapFind.Plugin.CodeScanner/README.md)**（`SnapFind.Plugin.CodeScanner` · API `v4` · [更新日志](./SnapFind.Plugin.CodeScanner/CHANGELOG.md)）  
  截图前置识别二维码与条形码，支持同框多码、深色反色、结构化展示与离线生成二维码钉屏。

- **[截图工坊](./SnapFind.Plugin.SnapStudio/README.md)**（`SnapFind.Plugin.SnapStudio` · API `v2` · [更新日志](./SnapFind.Plugin.SnapStudio/CHANGELOG.md)）  
  离线截图、标注、拼图与钉屏工具：支持窗口捕获、智能悬停打码及本体 OCR 联动。

- **[表格识别](./SnapFind.Plugin.TableOcr/README.md)**（`SnapFind.Plugin.TableOcr` · API `v3` · [更新日志](./SnapFind.Plugin.TableOcr/CHANGELOG.md)）  
  框选表格即刻识别为可编辑网格，支持连续多表合并、增强结构模型与 TSV / HTML / CSV / Markdown 导出。

- **[智能翻译](./SnapFind.Plugin.Translation/README.md)**（`SnapFind.Plugin.Translation` · API `v2` · [更新日志](./SnapFind.Plugin.Translation/CHANGELOG.md)）  
  多引擎并发翻译助手：支持 OCR 翻译、划词气泡与独立翻译窗，兼容内置引擎及自定义 AI 服务。

---

## 下载与安装

1. 前往 **[Latest Release](../../releases/latest)** 下载所需插件的 `.zip` 安装包（如 `SnapFind.Plugin.TableOcr_v1.0.2.zip`）。
2. 在宿主应用中依次打开 **SnapFind → 扩展插件 → 导入扩展插件**，选择下载的 `.zip` 文件即可安装。

> [!TIP]
> 本仓库采用**单一常驻 `latest` Release** 策略，所有插件的最新安装包、更新说明与 `SHA256SUMS.txt` 校验文件均集中维护于此。

如需本地核验压缩包完整性，可执行以下命令并与 Release 中的 `SHA256SUMS.txt` 比对：

```powershell
Get-FileHash .\SnapFind.Plugin.<Name>_v<Version>.zip -Algorithm SHA256
```

---

## 仓库结构

```text
SnapFind.Plugin/
├── SnapFind.Plugin.ClipboardHistory/  # 剪贴板历史插件
├── SnapFind.Plugin.CodeScanner/       # 二维码与条码插件
├── SnapFind.Plugin.SnapStudio/        # 截图工坊插件
├── SnapFind.Plugin.TableOcr/          # 表格识别插件
├── SnapFind.Plugin.Translation/       # 智能翻译插件
├── shared/                            # 共享宿主契约（SnapFind.Plugin.Abstractions）
├── scripts/                           # 脚手架、本地打包与发布说明生成脚本
├── templates/                         # 新插件工程模板
└── .github/workflows/                 # CI 增量构建与自动发布工作流
```

---

## 构建与发布

### 本地打包

在仓库根目录执行打包脚本（以 `SnapFind.Plugin.Translation` 为例）：

```powershell
pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.Translation
```

构建通过后，压缩包将输出至对应插件目录下的 `releases/<PluginId>_v<Version>.zip`（该目录仅用于本地产物输出，无需提交至 Git）。

### 自动发布与版本约定

- **增量构建发布**：代码合入 `main` 分支后，GitHub Actions 会自动检测变更插件并打包上传至 `latest` Release，同时刷新 `SHA256SUMS.txt`；若 `shared/` 契约目录发生改动，则会触发全量插件重建。
- **发布说明唯一来源**：各插件目录下的 `CHANGELOG.md` 用于自动生成 Release Notes。最新版本号必须置于顶部（格式如 `## [1.1.1] - 2026-12-06`），按时间倒序排列，分类固定使用 `### 新增` / `### 变更` / `### 修复` / `### 优化`。
- **版本号强校验**：修改插件代码时，需在**同一次提交**中同步更新 `plugin.json`、`.csproj` 的版本号及 `CHANGELOG.md` 对应版本段，否则构建将直接报错拦截。

---

## 开发新插件

在仓库根目录运行脚手架脚本即可生成标准目录结构的插件工程：

```powershell
pwsh -NoProfile -File .\scripts\New-Plugin.ps1 -Name <Name> -DisplayNameZh "<中文名>" -DisplayNameEn "<English Name>"
```

生成的 `SnapFind.Plugin.<Name>/` 目录默认采用统一扁平结构：

```text
SnapFind.Plugin.<Name>/
├── SnapFind.Plugin.<Name>.csproj   # 目标框架 net8.0-windows10.0.19041.0
├── plugin.json                     # 必填字段：id / name / version / apiVersion / entry / entryType
├── README.md                       # 插件简介、元信息、主要功能与打包说明
├── CHANGELOG.md                    # 发布说明来源，按版本记录变更
├── Plugin.cs                       # 插件入口（实现 IPlugin 等契约）
├── *.cs / *.xaml                   # 业务源码与界面文件
└── tests/                          # 可选：单元测试目录
```

`.csproj` 需引用共享契约并标记 `Private="false"`，避免将宿主接口重复打入插件包：

```xml
<ItemGroup>
  <ProjectReference Include="..\shared\SnapFind.Plugin.Abstractions\SnapFind.Plugin.Abstractions.csproj" Private="false" />
</ItemGroup>
```

开发完成后，请在仓库根目录执行 `.\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.<Name>`（及对应单元测试）验证通过后再提交 PR。
