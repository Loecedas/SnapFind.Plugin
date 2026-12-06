# SnapFind.Plugin

[SnapFind](https://github.com/Loecedas/SnapFind) 官方扩展插件集合，包含插件源码、共享契约与自动化构建发布脚本。

## 包含插件

- [**二维码与条码 (`SnapFind.Plugin.CodeScanner`)**](./SnapFind.Plugin.CodeScanner/README.md) — 截图前置识别二维码与条形码，支持同框多码、深色反色、结构化展示与离线生成二维码钉屏。
- [**截图工坊 (`SnapFind.Plugin.SnapStudio`)**](./SnapFind.Plugin.SnapStudio/README.md) — 离线截图、标注与钉屏工具：支持窗口捕获、智能悬停打码及本体 OCR 联动。
- [**表格识别 (`SnapFind.Plugin.TableOcr`)**](./SnapFind.Plugin.TableOcr/README.md) — 框选表格即刻识别为可编辑网格，支持连续多表合并、增强结构模型与 TSV / HTML / CSV / Markdown 导出。
- [**智能翻译 (`SnapFind.Plugin.Translation`)**](./SnapFind.Plugin.Translation/README.md) — 联网双引擎翻译助手：支持 OCR 结果就地翻译、划词气泡与独立翻译窗口。

## 下载与安装

前往本仓库 **[Releases](../../releases/latest)** 下载所需插件的 `.zip` 安装包，在 **SnapFind → 扩展插件 → 导入扩展插件** 中选择导入即可。

## 本地打包

在仓库根目录执行（以 `SnapFind.Plugin.Translation` 为例）：

```powershell
pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.Translation
```

打包产物将输出到对应插件目录下的 `releases/<PluginId>_v<Version>.zip`。

推送代码到 `main` 分支后，GitHub Actions 会自动检测发生变更的插件进行增量打包，并将新包更新到唯一常驻 Release（`latest`）中，同时自动刷新插件列表与校验文件。

## 发布说明约定

每个插件目录下的 `CHANGELOG.md` 是发布说明的唯一来源：

- 第一条就是最新已发布版本，格式 `## [1.1.1] - 2026-12-06`，倒序往下排；
- 小节分类用 `### 新增` / `### 变更` / `### 修复` / `### 优化`；
- 改代码时**同一次提交**里把 `plugin.json` 的 `version` 改掉并新增对应版本段；
- 缺少与 `version` 一致的段落时构建会直接失败。

## 开发与提交新插件

在仓库根目录执行脚手架脚本即可一键生成标准目录结构的插件工程：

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

`.csproj` 需引用共享契约并标记 `Private="false"`（避免将宿主接口打入插件包）：

```xml
<ItemGroup>
  <ProjectReference Include="..\shared\SnapFind.Plugin.Abstractions\SnapFind.Plugin.Abstractions.csproj" Private="false" />
</ItemGroup>
```

提交 PR 前，请先在仓库根目录运行 `.\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.<Name>` 验证编译与打包自检通过。
