# 表格识别 (SnapFind.Plugin.TableOcr)

框选屏幕表格即刻识别为可编辑网格，复用宿主内置 OCR 文本块坐标做行列聚类（支持有框线、无框线与含空单元格表格），并支持一键复制为 Excel 纯数据（TSV）或带格式表格（HTML）。

- 版本：`1.0.0`（`apiVersion: 3`）
- 权限：`capture` / `screenshot` / `ocr` / `clipboard` / `config` / `hotkey`
- 默认快捷键：`Ctrl + Alt + T`（也可通过托盘「插件 → 表格识别」触发，或在设置中改键）

## 主要功能

- **行列聚类重建**：按 OCR 块坐标自动对齐行列，保留空单元格占位。
- **可编辑结果窗**：支持单元格直接改字、`Enter` 跳格、右键增删行列、`Ctrl+Z` 撤销，以及表格 / Markdown / 纯文本三视图切换。
- **双复制与导出**：
  - **粘贴为纯数据**：仅写入 TSV，粘贴到 Excel / WPS 时只填数据不改表格样式；
  - **粘贴为表格**：写入 TSV + `CF_HTML`，粘贴到 Word / 飞书 / Notion 直接成表；
  - **导出 CSV**（UTF-8 BOM）与 **复制 Markdown**。

## 编译与打包

在 `SnapFind.Plugin` 仓库根目录运行：

```powershell
pwsh -NoProfile -File .\scripts\Build-Plugin.ps1 -ProjectDir .\SnapFind.Plugin.TableOcr
```

在 SnapFind「扩展插件 → 导入扩展插件」中选择生成的 `releases\SnapFind.Plugin.TableOcr_v1.0.0.zip` 即可。
