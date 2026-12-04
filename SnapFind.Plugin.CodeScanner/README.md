# 二维码与条码 (SnapFind.Plugin.CodeScanner)

截图时自动识别二维码与条形码，命中即直接输出码内容，未命中则照常走文字 OCR；支持同框多码、深色反色、小码放大、结构化展示与离线生成二维码钉屏。

- 版本：`1.0.0`（`apiVersion: 4`，需支持 `IOcrPreProcessor` 的 SnapFind 宿主）
- 权限：`screenshot` / `clipboard` / `config` / `ui`

## 主要功能

- **截图前置识别**：与 OCR 引擎选择解耦，RapidOCR 与 PaddleOCR 下均生效；命中码直接输出码内容，不混入多余 OCR 噪点。
- **解码增强与多码排序**：自动处理深色反色、小尺寸码 2× 放大及同框多码（按位置顺序编号）。
- **结构化展示**：自动将 Wi-Fi / 电子名片 / 两步验证令牌展开为易读格式。
- **生成二维码钉屏**：结果窗点击「生成二维码」即可离线生成悬浮钉屏二维码，支持保存 PNG 与一键复制图片。
- **剪贴板识码**：支持在插件设置中直接解码当前剪贴板中的图片。

## 编译与打包

在 `SnapFind.Plugin` 仓库根目录运行：

```powershell
pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.CodeScanner
```

在 SnapFind「扩展插件 → 导入扩展插件」中选择生成的 `SnapFind.Plugin.CodeScanner\releases\SnapFind.Plugin.CodeScanner_v1.0.0.zip` 即可。
