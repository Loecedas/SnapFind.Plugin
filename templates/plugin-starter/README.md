# __NAME_ZH__ (`__PLUGIN_ID__`)

__DESC_ZH__

## 功能特性

- 支持一键触发命令与配置持久化
- 原生中英双语适配

## 更新日志

见 [CHANGELOG.md](./CHANGELOG.md)。发布说明会自动取用其中与 `plugin.json` 版本号一致的段落。

## 本地开发与打包

在仓库根目录执行：

```powershell
pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\__PLUGIN_ID__
```

运行单元测试：

```powershell
dotnet test .\__PLUGIN_ID__\tests\__PLUGIN_ID__.Tests.csproj
```
