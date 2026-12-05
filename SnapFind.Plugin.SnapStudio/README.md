# 截图工坊 (SnapFind.Plugin.SnapStudio)

离线截图、标注与钉屏工具：支持窗口捕获、智能悬停打码（马赛克 / 高斯模糊）及本体 OCR 联动。

- 版本：`1.0.1`（`apiVersion: 2`）
- 权限：`hotkey` / `clipboard` / `config` / `screenshot` / `capture` / `ocr` / `ui`
- 默认快捷键：`Ctrl + Shift + A`（可在插件设置中修改）

## 主要功能

- **无遮挡窗口捕获与元素吸附**：选区阶段支持 UI Automation 元素级智能吸附，按 `Tab` 打开纵向窗口列表，支持悬停高亮与 `PrintWindow` 捕获。
- **标注解码**：矩形、椭圆、箭头、画笔、荧光笔、文字、序号、马赛克与高斯模糊智能悬停打码，支持一键还原。
- **钉屏贴图**：支持 1:1 原尺寸悬浮置顶贴图、滚轮缩放、复制与保存。
- **OCR 联动**：选区后可直接调用 SnapFind 本体 OCR 识别。

## 编译与打包

在 `SnapFind.Plugin` 仓库根目录运行：

```powershell
pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.SnapStudio
```

在 SnapFind「扩展插件 → 导入扩展插件」中选择生成的 `SnapFind.Plugin.SnapStudio\releases\SnapFind.Plugin.SnapStudio_v1.0.1.zip` 即可。
