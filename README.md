# SnapFind.Plugin

[SnapFind](https://github.com/Loecedas/SnapFind) 官方扩展插件集合，包含插件源码、共享契约与自动化构建发布脚本。

## 插件列表

| 插件 | ID | 简介 | 说明文档 |
|---|---|---|---|
| **截图工坊** | `SnapFind.Plugin.SnapStudio` | 离线截图、标注与钉屏工具：支持窗口捕获、智能悬停打码及本体 OCR 联动 | [查看详情](./SnapFind.Plugin.SnapStudio/README.md) |
| **表格识别** | `SnapFind.Plugin.TableOcr` | 框选表格即刻识别为可编辑网格，支持 TSV、HTML、CSV 与 Markdown 导出 | [查看详情](./SnapFind.Plugin.TableOcr/README.md) |
| **智能翻译** | `SnapFind.Plugin.Translation` | 联网双引擎翻译助手：支持 OCR 结果就地翻译、划词气泡与独立翻译窗口 | [查看详情](./SnapFind.Plugin.Translation/README.md) |

## 下载与安装

1. 前往本仓库的 **[Releases](../../releases/latest)** 页面（所有插件的最新安装包均汇总在该版本下）；
2. 下载所需插件的 `.zip` 安装包；
3. 打开 **SnapFind → 扩展插件 → 导入扩展插件**，选择下载的 `.zip` 文件即可。

## 仓库结构

```text
SnapFind.Plugin/
├── shared/SnapFind.Plugin.Abstractions/   # 宿主共享接口与契约
├── scripts/
│   ├── Build-Plugin.ps1                   # 单插件编译与打包脚本
│   └── Generate-ReleaseNotes.ps1          # Release 插件汇总说明生成脚本
├── SnapFind.Plugin.SnapStudio/            # 截图工坊插件
├── SnapFind.Plugin.TableOcr/              # 表格识别插件
└── SnapFind.Plugin.Translation/           # 智能翻译插件
```

## 本地打包

在仓库根目录执行（以 `SnapFind.Plugin.Translation` 为例）：

```powershell
pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.Translation
```

打包产物将输出到对应插件目录下的 `releases/<PluginId>_v<Version>.zip`。

推送代码到 `main` 分支后，GitHub Actions 会自动检测发生变更的插件进行增量打包，并将新包更新到唯一常驻 Release（`latest`）中，同时自动刷新该版本的插件一览与校验文件。

## 开发与提交新插件

在仓库根目录新建 `SnapFind.Plugin.<Name>/` 目录即可接入自动化构建与发布，推荐采用通用扁平结构：

```text
SnapFind.Plugin.<Name>/
├── SnapFind.Plugin.<Name>.csproj   # 目标框架 net8.0-windows10.0.19041.0
├── plugin.json                     # 必填字段：id / name / version / apiVersion / entry / entryType
├── README.md                       # 插件简介、元信息、主要功能与打包说明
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
