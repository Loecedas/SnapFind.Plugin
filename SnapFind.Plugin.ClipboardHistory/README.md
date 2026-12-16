# 剪贴板历史 (`SnapFind.Plugin.ClipboardHistory`)

纯本地 Windows 剪贴板历史插件：记录纯文本、富文本（RTF/HTML）、图片与文件路径，支持自定义保留天数与自动清理、密码管理器隐私过滤、来源应用/日期筛选，以及联动 SnapFind 本体 OCR 检索截图文字。

## 功能特性

- **全格式本地记录**：基于 Win32 `AddClipboardFormatListener` 零轮询捕获文本、RTF/HTML 富文本、图片（磁盘落盘避免常驻内存膨胀）与 `CF_HDROP` 文件列表。
- **保留时间与自动清理**：支持 1 / 3 / 7 / 14 / 30 天与永久保留，启动时与每小时自动清理过期条目及孤立图片，置顶收藏项豁免清理。
- **隐私安全过滤**：自动忽略 `ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory` 等 Windows 敏感标记及可自定义的密码管理器进程黑名单。
- **极简单栏交互与气泡预览**：自适应搜索结果高度，全套矢量 SVG 图标，支持 `Enter` 原样写回、`Shift+Enter` 纯文本写回、`Delete` 删除、`P` 置顶、`Space` 或点击预览图标呼出气泡预览。
- **图片文字搜索**：单队列串行调用 SnapFind 本体 OCR 引擎（默认自动识别 ≤ 2 MB 图片，也可设为手动或关闭），直接搜索截图内的文字。

## 更新日志

见 [CHANGELOG.md](./CHANGELOG.md)。

## 本地开发与打包

将本目录置于 `SnapFind.Plugin` 仓库根目录后执行：

```powershell
pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.ClipboardHistory
```

运行单元测试：

```powershell
dotnet test .\SnapFind.Plugin.ClipboardHistory\tests\SnapFind.Plugin.ClipboardHistory.Tests.csproj
```
