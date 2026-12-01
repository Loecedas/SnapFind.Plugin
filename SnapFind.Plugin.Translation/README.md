# 智能翻译 (SnapFind.Plugin.Translation)

联网双引擎翻译助手：支持 OCR 结果窗口就地翻译、划词气泡翻译与独立翻译窗口，并内置本地离线繁简互转。

- 版本：`1.1.0`（`apiVersion: 2`）
- 权限：`network` / `config` / `hotkey` / `clipboard`
- 默认快捷键：`Ctrl + Alt + Shift + T` 打开翻译窗口；划词翻译默认未绑定（可在插件设置中修改）

## 主要功能

- **OCR 结果就地翻译**：在识别结果窗口底栏点击「翻译」展开内嵌译文区，支持切换目标语言、一键复制或在独立窗口打开。
- **划词翻译气泡**：在任意程序选中文字后触发划词热键，于光标附近弹出译文气泡，支持置顶、复制与展开原文对照。
- **独立翻译窗口**：支持自动检测语种与 16 种语言互译，`Enter` 翻译、`Shift + Enter` 换行、`Ctrl + Enter` 复制并关闭。
- **双通道与离线繁简**：支持哔哩哔哩 Index-Translate 与微软 Edge 翻译（并行请求、失败隔离与重试，动态感知系统代理）；繁简互转基于本地 Win32 `LCMapString` 离线完成。

## 编译与打包

在 `SnapFind.Plugin` 仓库根目录运行：

```powershell
pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.Translation
```

在 SnapFind「扩展插件 → 导入扩展插件」中选择生成的 `releases\SnapFind.Plugin.Translation_v1.1.0.zip` 即可。
