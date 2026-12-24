<div align="center">

# SnapFind.Plugin

**SnapFind 官方扩展插件仓库** — 包含官方插件源码、SDK 与打包工具

<p>
  <a href="../../actions/workflows/plugin-ci-release.yml"><img src="https://img.shields.io/github/actions/workflow/status/Loecedas/SnapFind.Plugin/plugin-ci-release.yml?label=CI&style=flat&logo=githubactions&logoColor=white" alt="CI Status" /></a>
  <img src="https://img.shields.io/badge/SnapFind-%3E%20v2.6.3-0078D4?style=flat" alt="SnapFind > v2.6.3" />
  <img src="https://img.shields.io/badge/Windows-10%2F11-0078D4?style=flat&logo=windows&logoColor=white" alt="Windows 10/11" />
  <img src="https://img.shields.io/badge/macOS-14%2B%20%C2%B7%20Apple%20Silicon-111827?style=flat&logo=apple&logoColor=white" alt="macOS 14+ Apple Silicon" />
</p>

</div>

---

## 插件列表

本仓库为 [SnapFind](https://github.com/Loecedas/SnapFind) 提供官方扩展插件源码与发行包（需 **SnapFind 高于 `v2.6.3` 的版本**）：

- **剪贴板历史**（`SnapFind.Plugin.ClipboardHistory` · `v2.0.0`）  
  纯本地剪贴板历史：支持文本/图片/文件记录、按需 OCR、自动粘贴与应用过滤。

- **二维码与条码**（`SnapFind.Plugin.CodeScanner` · `v2.0.0`）  
  截图前置识别二维码与条码，支持多码、反色增强、结构化解析与生成二维码钉屏。

- **截图工坊**（`SnapFind.Plugin.SnapStudio` · `v2.0.0`）  
  离线截图、标注、拼图与钉屏工具：支持窗口捕获、智能悬停打码及本体 OCR 联动。

- **表格识别**（`SnapFind.Plugin.TableOcr` · `v2.0.0`）  
  框选表格识别为可编辑网格，支持连续多表合并和 TSV / HTML / CSV / Markdown 导出。

- **智能翻译**（`SnapFind.Plugin.Translation` · `v2.0.0`）  
  多引擎翻译助手，支持 OCR 翻译、划词气泡与独立翻译窗，兼容内置引擎及自定义 AI 服务。

> [!NOTE]
> macOS 版（当前仅支持 Apple Silicon M 系列芯片）及其插件支持仍处于早期测试阶段，部分功能与交互仍在持续完善中，如遇异常欢迎提交 Issue 反馈。

---

## 下载与安装

1. 确认宿主应用为 **SnapFind 高于 `v2.6.3` 的版本**（`v2.6.3` 及更低版本无法正常导入或启用）。
2. 前往 **[Latest Release](../../releases/latest)** 下载对应插件的 `.zip` 安装包（例如 `SnapFind.Plugin.TableOcr_v2.0.0.zip`）。
3. 打开 **SnapFind → 设置 → 扩展插件 → 导入扩展插件**，选择下载的 `.zip` 文件即可安装并启用。

安装前如需核验文件完整性，可在本地计算 SHA-256 并与 Release 说明中的校验值比对：

```powershell
# Windows
Get-FileHash .\SnapFind.Plugin.<Name>_v<Version>.zip -Algorithm SHA256
```

```bash
# macOS
shasum -a 256 ./SnapFind.Plugin.<Name>_v<Version>.zip
```

---

## 仓库结构

```text
SnapFind.Plugin/
├── extensions/                          # 官方扩展插件源码
│   ├── SnapFind.Plugin.ClipboardHistory/ # 剪贴板历史插件
│   ├── SnapFind.Plugin.CodeScanner/      # 二维码与条码插件
│   ├── SnapFind.Plugin.SnapStudio/       # 截图工坊插件
│   ├── SnapFind.Plugin.TableOcr/         # 表格识别插件
│   └── SnapFind.Plugin.Translation/      # 智能翻译插件
├── sdk/                                 # 插件开发 SDK 与类型定义
├── runtime/                             # macOS QuickJS-ng 插件运行时源码
├── scripts/                             # 脚手架、打包与静态检查脚本
├── templates/                           # 插件工程模板
└── .github/workflows/                   # 插件校验打包与运行时构建工作流
```

---

## 开发新插件

### 1. 生成插件工程

环境要求：Node.js 22+（生成 `.zip` 需本地具备 `python` 或 `python3`）。

```bash
node scripts/new-plugin.mjs --name MyPlugin --zh "我的插件" --en "My Plugin"
```

### 2. 打包与静态检查

```bash
node scripts/build-plugin.mjs extensions/SnapFind.Plugin.MyPlugin
node scripts/test-plugin.mjs extensions/SnapFind.Plugin.MyPlugin
```

打包产物输出至 `extensions/<PluginId>/releases/<PluginId>_v<Version>.zip`（已加入 `.gitignore`）。

### 3. 运行模板测试

```bash
node --test templates/plugin-starter-ts/tests/plugin.test.mjs
```

### 4. 开发约定

- **单份源码双端通用**：不要在插件代码里写 `if (isWindows)`、`if (isMac)` 或 `process.platform` 分支，平台差异统一通过宿主 API 处理。
- **最小权限原则**：只在 `plugin.json` 的 `permissions` 中声明实际用到的权限。
- **双语字段完整**：提供 `name` / `nameEn`、`description` / `descriptionEn` 与 `features` / `featuresEn`。
- **保持插件 `id` 稳定**：发布后的 `id` 作为用户配置和数据目录标识，建议不要随意更改。

---

## 构建与运行时

- **Windows 宿主**：已内嵌 `Jint` 运行时，直接随 `SnapFind.exe` 加载插件 JS，无需额外文件。
- **macOS 宿主**：使用 `runtime/` 编译的独立 `snapfind-plugin-host`（C + QuickJS-ng），通过 JSON-RPC 2.0 over stdio 沙箱运行。

如需在本地单独构建 `snapfind-plugin-host`（需要 `cmake` 与 C 编译器）：

```powershell
# Windows
pwsh -NoProfile -File runtime/scripts/build-runtime.ps1
```

```bash
# macOS
bash runtime/scripts/build-runtime.sh
```

---

## 参与贡献

欢迎通过 Issue 反馈问题，或通过 Pull Request 提交新插件与改进。提交前请确认：

1. 已在本地执行 `node scripts/build-plugin.mjs <dir>` 与 `node scripts/test-plugin.mjs <dir>` 且无报错。
2. 插件 `plugin.json` 中的版本号、`minAppVersion`、权限与中英文字段均已准确填写。
3. 提交信息遵循英文 Conventional Commits 格式（如 `feat(translation): add provider preset`）。
