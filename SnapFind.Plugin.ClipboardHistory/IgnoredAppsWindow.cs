using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.ClipboardHistory;

/// <summary>
/// 独立可视化「管理忽略的来源应用」选择器窗口：
/// - 正在运行：扫描有主窗口的用户桌面进程（过滤系统壳层与宿主自身），通过 QueryFullProcessImageName 提取真实图标
/// - 已安装软件：扫描 Windows 注册表 Uninstall 项（过滤系统组件、更新补丁与运行库），支持 .ico / .exe / .dll 图标提取及 Squirrel/InstallLocation 主程序反查
/// - 已屏蔽：仅展示本机实际检测到（运行中/已安装）或用户通过文件框手动添加的应用
/// </summary>
public sealed class IgnoredAppsWindow : Window
{
    private sealed class AppCandidate
    {
        public string DisplayName { get; set; } = "";
        public string ProcessName { get; set; } = "";
        public string? ExePath { get; set; }
        public bool IsRunning { get; set; }
        public bool IsInstalled { get; set; }
        public bool IsUserBrowsed { get; set; }
        public BitmapSource? Icon { get; set; }
    }

    private static readonly HashSet<string> ExcludedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "SnapFind",
        "TextInputHost",
        "ApplicationFrameHost",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "SearchApp",
        "SearchUI",
        "LockApp",
        "SystemSettings",
        "explorer",
        "Taskmgr",
        "dwm",
        "csrss",
        "winlogon",
        "ctfmon",
        "conhost",
        "RuntimeBroker",
        "sihost",
        "Widgets",
        "WidgetService",
        "PhoneExperienceHost",
        "ScreenClippingHost",
        "msedgewebview2",
        "dllhost",
        "svchost",
        "consent",
        "SecurityHealthSystray",
        "CredentialUIBroker",
        "PickerHost",
        "OpenWith",
        "ShellHost",
        "CrossDeviceResume"
    };

    private static readonly string[] ExcludedInstalledKeywords =
    {
        "Microsoft Visual C++",
        "Microsoft .NET",
        "Microsoft Windows Desktop Runtime",
        "Microsoft ASP.NET",
        "Windows Software Development Kit",
        "Windows SDK",
        "Windows Driver",
        "Update for ",
        "Security Update",
        "Hotfix",
        "Redistributable",
        "Documentation Manager",
        "Microsoft Edge WebView2",
        "DirectX",
        "Vulkan Run Time",
        "Vulkan Runtime",
        "OpenAL",
        "PhysX",
        "NVIDIA Graphics Driver",
        "NVIDIA FrameView",
        "NVIDIA HD Audio",
        "NVIDIA USBC",
        "Realtek ",
        "Bonjour",
        "Intel(R) "
    };

    private static readonly string[] IgnoredExeKeywords =
    {
        "unins",
        "uninstall",
        "update.exe",
        "updater",
        "setup",
        "install",
        "crashpad",
        "crashreporter",
        "crashhandler",
        "elevate",
        "helper",
        "squirrel"
    };

    private readonly IHostServices _host;
    private readonly List<AppCandidate> _catalog = new();
    private readonly HashSet<string> _blockedTokens;
    private readonly TextBox _searchBox;
    private readonly TextBlock _searchPlaceholder;
    private readonly TextBlock _blockedCountText;
    private readonly UniformGrid _segTabsPanel;
    private readonly StackPanel _listPanel;
    private string _activeTab = "running"; // running | installed | blocked
    private bool _isLoading = true;
    private bool _isClosed;

    public IgnoredAppsWindow(IHostServices host)
    {
        _host = host;
        ClipboardConfig cfg = ClipboardConfig.LoadFromHost(host);
        _blockedTokens = new HashSet<string>(cfg.GetIgnoredTokens(), StringComparer.OrdinalIgnoreCase);

        Title = ClipboardHistoryPlugin.L("管理忽略的来源应用", "Manage Ignored Apps");
        Width = 472;
        Height = 528;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        PluginTheme.ApplyWindowChrome(this);

        var root = new Grid { Margin = new Thickness(16, 14, 16, 14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 标题
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 搜索与分段
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 列表
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 底部操作

        // Row 0: 标题栏
        var head = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel();
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var shield = ClipboardSvgIcons.Create(ClipboardSvgIcons.Shield, 15, GetBrush("ThemeAccent", "#0067C0"));
        shield.Margin = new Thickness(0, 0, 6, 0);
        titleRow.Children.Add(shield);
        titleRow.Children.Add(new TextBlock
        {
            Text = ClipboardHistoryPlugin.L("管理忽略的来源应用", "Manage Ignored Apps"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextMain", "#0F172A")
        });
        titleStack.Children.Add(titleRow);
        titleStack.Children.Add(new TextBlock
        {
            Text = ClipboardHistoryPlugin.L("开启屏蔽后，来自该应用的复制内容不会写入历史（常见密码管理器已默认静默保护）", "Blocked apps won't be recorded (common password managers are protected silently)"),
            FontSize = 11,
            Foreground = GetBrush("TextMuted", "#64748B"),
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(titleStack, 0);
        head.Children.Add(titleStack);

        _blockedCountText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = HexBrush("#DC2626"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 2, 0, 0)
        };
        Grid.SetColumn(_blockedCountText, 1);
        head.Children.Add(_blockedCountText);
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        // Row 1: 搜索框 + 三列等宽分段标签
        var controls = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var searchBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = GetBrush("ThemeInputBg", "#F1F5F9"),
            BorderBrush = GetBrush("ThemeInputBorder", "#E2E8F0"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 0, 9, 0),
            Height = 32,
            Margin = new Thickness(0, 0, 0, 8)
        };
        var searchInner = new Grid();
        searchInner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchInner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sIcon = ClipboardSvgIcons.Create(ClipboardSvgIcons.Search, 13, GetBrush("TextMuted", "#64748B"));
        sIcon.VerticalAlignment = VerticalAlignment.Center;
        sIcon.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(sIcon, 0);
        searchInner.Children.Add(sIcon);

        _searchPlaceholder = new TextBlock
        {
            Text = ClipboardHistoryPlugin.L("搜索软件名称或 .exe 进程名...", "Search app name or .exe..."),
            FontSize = 12.5,
            Foreground = GetBrush("TextMuted", "#94A3B8"),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        Grid.SetColumn(_searchPlaceholder, 1);
        searchInner.Children.Add(_searchPlaceholder);

        _searchBox = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = GetBrush("TextMain", "#0F172A"),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _searchBox.TextChanged += (_, _) =>
        {
            _searchPlaceholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            RenderList();
        };
        Grid.SetColumn(_searchBox, 1);
        searchInner.Children.Add(_searchBox);
        searchBorder.Child = searchInner;
        controls.Children.Add(searchBorder);

        var segBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = GetBrush("ThemeInputBg", "#F1F5F9"),
            Padding = new Thickness(3)
        };
        _segTabsPanel = new UniformGrid { Columns = 3, Rows = 1 };
        segBorder.Child = _segTabsPanel;
        controls.Children.Add(segBorder);

        Grid.SetRow(controls, 1);
        root.Children.Add(controls);

        // Row 2: 应用列表
        _listPanel = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = _listPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        // Row 3: 底部按钮（浏览本地 exe + 保存生效）
        var foot = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var browseBtn = new Button
        {
            Padding = new Thickness(10, 6, 10, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand
        };
        var browseContent = new StackPanel { Orientation = Orientation.Horizontal };
        var folderIcon = ClipboardSvgIcons.Create(ClipboardSvgIcons.Folder, 13, GetBrush("TextMain", "#0F172A"));
        folderIcon.Margin = new Thickness(0, 0, 6, 0);
        browseContent.Children.Add(folderIcon);
        browseContent.Children.Add(new TextBlock
        {
            Text = ClipboardHistoryPlugin.L("浏览本地程序 (.exe)…", "Browse .exe…"),
            FontSize = 12
        });
        browseBtn.Content = browseContent;
        PluginTheme.ApplySecondaryButton(browseBtn);
        browseBtn.Click += (_, _) => BrowseLocalExe();
        Grid.SetColumn(browseBtn, 0);
        foot.Children.Add(browseBtn);

        var saveBtn = new Button
        {
            Content = ClipboardHistoryPlugin.L("保存并生效", "Save & Apply"),
            Padding = new Thickness(14, 6, 14, 6),
            FontSize = 12,
            Cursor = Cursors.Hand
        };
        PluginTheme.ApplyPrimaryButton(saveBtn);
        saveBtn.Click += (_, _) =>
        {
            ClipboardConfig.SaveIgnoredTokens(_host, _blockedTokens);
            _host.ShowNotification(
                ClipboardHistoryPlugin.L("剪贴板历史", "Clipboard History"),
                ClipboardHistoryPlugin.L($"已保存 {_blockedTokens.Count} 条自定义应用屏蔽规则。", $"Saved {_blockedTokens.Count} custom ignored app rule(s)."));
            Close();
        };
        Grid.SetColumn(saveBtn, 1);
        foot.Children.Add(saveBtn);

        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        Content = root;

        Closed += (_, _) => _isClosed = true;
        RebuildTabs();
        RenderList();
        StartAsyncCatalogScan();
    }

    private void StartAsyncCatalogScan()
    {
        _isLoading = true;
        var initialBlocked = new HashSet<string>(_blockedTokens, StringComparer.OrdinalIgnoreCase);

        _ = Task.Run(() =>
        {
            (List<AppCandidate> items, List<string> legacyToRemove) = ScanCatalogBackground(initialBlocked);
            if (_isClosed) return;

            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed) return;
                foreach (string legacy in legacyToRemove) _blockedTokens.Remove(legacy);
                _catalog.Clear();
                _catalog.AddRange(items);
                _isLoading = false;
                RebuildTabs();
                RenderList();
            });
        });
    }

    private static (List<AppCandidate> Items, List<string> LegacyToRemove) ScanCatalogBackground(HashSet<string> blockedSnapshot)
    {
        var map = new Dictionary<string, AppCandidate>(StringComparer.OrdinalIgnoreCase);

        // 1. 正在运行且带主窗口的用户桌面进程（过滤 Windows 系统组件与宿主自身）
        try
        {
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero) continue;
                    if (ExcludedSystemProcesses.Contains(p.ProcessName)) continue;

                    string? path = TryGetProcessPath(p);
                    if (IsSystemDirectoryExe(path)) continue;

                    string exe = p.ProcessName + ".exe";
                    string desc = p.ProcessName;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        try
                        {
                            FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(path);
                            string? fd = !string.IsNullOrWhiteSpace(fvi.FileDescription)
                                ? fvi.FileDescription.Trim()
                                : fvi.ProductName?.Trim();
                            if (!string.IsNullOrWhiteSpace(fd)) desc = fd;
                        }
                        catch { }
                    }

                    BitmapSource? icon = LoadIconFromPath(path, 0);
                    if (!map.TryGetValue(exe, out AppCandidate? item))
                    {
                        item = new AppCandidate
                        {
                            DisplayName = desc,
                            ProcessName = exe,
                            ExePath = path,
                            IsRunning = true,
                            Icon = icon
                        };
                        map[exe] = item;
                    }
                    else
                    {
                        item.IsRunning = true;
                        if (string.IsNullOrEmpty(item.ExePath) && !string.IsNullOrEmpty(path)) item.ExePath = path;
                        item.Icon ??= icon;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        // 2. 扫描注册表已安装用户桌面软件
        ScanUninstallKey(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall", map);
        ScanUninstallKey(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall", map);
        ScanUninstallKey(Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", map);

        // 3. 清理旧版残留且本机未安装的默认密码管理器条目（已由后台静默保护接管）
        var builtInSet = new HashSet<string>(ClipboardConfig.BuiltInPasswordManagers, StringComparer.OrdinalIgnoreCase);
        var toRemove = new List<string>();
        foreach (string token in blockedSnapshot)
        {
            bool detectedOnPc = map.Values.Any(v => MatchesRule(v, token));
            if (detectedOnPc) continue;

            if (builtInSet.Contains(token) || builtInSet.Contains(token + ".exe"))
            {
                toRemove.Add(token);
            }
            else
            {
                map[token] = new AppCandidate
                {
                    DisplayName = token,
                    ProcessName = token,
                    IsUserBrowsed = true
                };
            }
        }

        List<AppCandidate> ordered = map.Values
            .OrderByDescending(c => c.IsRunning)
            .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (ordered, toRemove);
    }

    private static void ScanUninstallKey(RegistryKey root, string subPath, Dictionary<string, AppCandidate> map)
    {
        try
        {
            using RegistryKey? key = root.OpenSubKey(subPath);
            if (key == null) return;

            foreach (string name in key.GetSubKeyNames())
            {
                try
                {
                    using RegistryKey? sub = key.OpenSubKey(name);
                    if (sub == null) continue;

                    // 跳过系统组件、子更新包与补丁
                    if (sub.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (!string.IsNullOrWhiteSpace(sub.GetValue("ParentKeyName") as string)) continue;
                    if (sub.GetValue("ReleaseType") is string rt &&
                        (rt.Contains("Update", StringComparison.OrdinalIgnoreCase) ||
                         rt.Contains("Hotfix", StringComparison.OrdinalIgnoreCase) ||
                         rt.Contains("Security", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    string? displayName = (sub.GetValue("DisplayName") as string)?.Trim();
                    if (string.IsNullOrWhiteSpace(displayName)) continue;
                    if (IsExcludedInstalledName(displayName)) continue;

                    string? displayIcon = sub.GetValue("DisplayIcon") as string;
                    string? installLocation = sub.GetValue("InstallLocation") as string;

                    (string? exePath, string? iconPath, int iconIndex) = ResolveExeAndIcon(displayIcon, installLocation, displayName);
                    if (IsSystemDirectoryExe(exePath)) continue;

                    BitmapSource? icon = LoadIconFromPath(iconPath ?? exePath, iconIndex);
                    if (icon == null && !string.IsNullOrEmpty(exePath) && !string.Equals(iconPath, exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        icon = LoadIconFromPath(exePath, 0);
                    }

                    // 既无主程序 .exe 又无有效图标的条目通常是无头组件/文档包，跳过保持列表整洁
                    if (string.IsNullOrEmpty(exePath) && icon == null) continue;

                    string procName = !string.IsNullOrEmpty(exePath)
                        ? System.IO.Path.GetFileName(exePath)
                        : displayName;
                    string procNoExt = procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? procName[..^4]
                        : procName;
                    if (ExcludedSystemProcesses.Contains(procNoExt)) continue;

                    if (map.TryGetValue(procName, out AppCandidate? existing))
                    {
                        existing.IsInstalled = true;
                        if (string.IsNullOrEmpty(existing.ExePath) && !string.IsNullOrEmpty(exePath))
                        {
                            existing.ExePath = exePath;
                        }
                        existing.Icon ??= icon;
                    }
                    else
                    {
                        map[procName] = new AppCandidate
                        {
                            DisplayName = displayName,
                            ProcessName = procName,
                            ExePath = exePath,
                            IsInstalled = true,
                            Icon = icon
                        };
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static bool IsExcludedInstalledName(string displayName)
    {
        foreach (string kw in ExcludedInstalledKeywords)
        {
            if (displayName.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsSystemDirectoryExe(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(winDir)) return false;

        string normalized = exePath.Replace('/', '\\');
        return normalized.StartsWith(System.IO.Path.Combine(winDir, "SystemApps") + "\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(System.IO.Path.Combine(winDir, "System32") + "\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(System.IO.Path.Combine(winDir, "SysWOW64") + "\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(System.IO.Path.Combine(winDir, "ImmersiveControlPanel") + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? ExePath, string? IconPath, int IconIndex) ResolveExeAndIcon(
        string? rawDisplayIcon,
        string? installLocation,
        string displayName)
    {
        string? iconPath = null;
        int iconIndex = 0;
        string? exePath = null;

        if (!string.IsNullOrWhiteSpace(rawDisplayIcon))
        {
            (string? parsedPath, int parsedIdx) = ParseIconSpec(rawDisplayIcon);
            if (!string.IsNullOrEmpty(parsedPath) && File.Exists(parsedPath))
            {
                string ext = System.IO.Path.GetExtension(parsedPath);
                if (ext.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    iconPath = parsedPath;
                    iconIndex = parsedIdx;
                }

                if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !IsIgnoredInstallerExe(parsedPath))
                {
                    exePath = parsedPath;
                }
            }
        }

        // 若未拿到主 exe（例如 Discord 的 DisplayIcon 指向 app.ico 或 Update.exe），从安装目录及图标目录反查
        if (string.IsNullOrEmpty(exePath))
        {
            string? searchRoot = null;
            if (!string.IsNullOrWhiteSpace(installLocation))
            {
                string trimmedLoc = installLocation.Trim().Trim('"');
                if (Directory.Exists(trimmedLoc)) searchRoot = trimmedLoc;
            }
            if (searchRoot == null && !string.IsNullOrEmpty(iconPath))
            {
                string? dir = System.IO.Path.GetDirectoryName(iconPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) searchRoot = dir;
            }

            if (searchRoot != null)
            {
                exePath = FindMainExeInDirectory(searchRoot, displayName);
            }
        }

        iconPath ??= exePath;
        return (exePath, iconPath, iconIndex);
    }

    private static (string? Path, int Index) ParseIconSpec(string raw)
    {
        string cleaned = Environment.ExpandEnvironmentVariables(raw.Trim());
        int index = 0;

        if (cleaned.StartsWith('"'))
        {
            int endQuote = cleaned.IndexOf('"', 1);
            if (endQuote > 1)
            {
                string pathPart = cleaned[1..endQuote].Trim();
                string rest = cleaned[(endQuote + 1)..].Trim();
                if (rest.StartsWith(',') && int.TryParse(rest[1..].Trim(), out int parsed))
                {
                    index = parsed;
                }
                return (pathPart, index);
            }
        }

        int comma = cleaned.LastIndexOf(',');
        if (comma > 0 && int.TryParse(cleaned[(comma + 1)..].Trim(), out int idx))
        {
            return (cleaned[..comma].Trim().Trim('"'), idx);
        }

        return (cleaned.Trim('"'), 0);
    }

    private static bool IsIgnoredInstallerExe(string filePath)
    {
        string fileName = System.IO.Path.GetFileName(filePath);
        foreach (string kw in IgnoredExeKeywords)
        {
            if (fileName.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string? FindMainExeInDirectory(string rootDir, string displayName)
    {
        try
        {
            var candidates = new List<string>();
            candidates.AddRange(Directory.EnumerateFiles(rootDir, "*.exe", SearchOption.TopDirectoryOnly));

            // 兼容 Electron / Squirrel 应用（如 Discord / Notion 等位于 app-x.y.z 子目录）
            foreach (string subDir in Directory.EnumerateDirectories(rootDir, "app-*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    candidates.AddRange(Directory.EnumerateFiles(subDir, "*.exe", SearchOption.TopDirectoryOnly));
                }
                catch { }
            }

            List<string> valid = candidates.Where(f => !IsIgnoredInstallerExe(f)).ToList();
            if (valid.Count == 0) return null;

            string compactDisplay = new string(displayName.Where(char.IsLetterOrDigit).ToArray());
            if (compactDisplay.Length >= 2)
            {
                string? exact = valid.FirstOrDefault(f =>
                {
                    string stem = new string(System.IO.Path.GetFileNameWithoutExtension(f).Where(char.IsLetterOrDigit).ToArray());
                    return stem.Length >= 2 &&
                           (compactDisplay.Contains(stem, StringComparison.OrdinalIgnoreCase) ||
                            stem.Contains(compactDisplay, StringComparison.OrdinalIgnoreCase));
                });
                if (exact != null) return exact;
            }

            return valid[0];
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetProcessPath(Process process)
    {
        try
        {
            string? path = process.MainModule?.FileName;
            if (!string.IsNullOrEmpty(path)) return path;
        }
        catch { }

        // 高权限进程回退：使用 PROCESS_QUERY_LIMITED_INFORMATION 读取完整路径
        IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
        if (hProc == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (QueryFullProcessImageName(hProc, 0, sb, ref size) && size > 0)
            {
                return sb.ToString();
            }
        }
        catch { }
        finally
        {
            _ = CloseHandle(hProc);
        }
        return null;
    }

    private void BrowseLocalExe()
    {
        var dialog = new OpenFileDialog
        {
            Title = ClipboardHistoryPlugin.L("选择要忽略的应用程序 (.exe)", "Select application executable (.exe)"),
            Filter = "Executable (*.exe)|*.exe",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;

        string filePath = dialog.FileName;
        string exeName = System.IO.Path.GetFileName(filePath);
        string desc = exeName;
        try
        {
            string? fd = FileVersionInfo.GetVersionInfo(filePath).FileDescription?.Trim();
            if (!string.IsNullOrWhiteSpace(fd)) desc = fd;
        }
        catch { }

        if (!_catalog.Any(c => string.Equals(c.ProcessName, exeName, StringComparison.OrdinalIgnoreCase)))
        {
            _catalog.Insert(0, new AppCandidate
            {
                DisplayName = desc,
                ProcessName = exeName,
                ExePath = filePath,
                IsUserBrowsed = true,
                Icon = LoadIconFromPath(filePath, 0)
            });
        }

        _blockedTokens.Add(exeName);
        _activeTab = "blocked";
        RebuildTabs();
        RenderList();
    }

    private void RebuildTabs()
    {
        _segTabsPanel.Children.Clear();
        int runningCount = _catalog.Count(c => c.IsRunning);
        int installedCount = _catalog.Count(c => c.IsInstalled);
        int blockedCount = _catalog.Count(IsCandidateBlocked);

        _blockedCountText.Text = ClipboardHistoryPlugin.L($"已屏蔽 {blockedCount} 个", $"{blockedCount} blocked");

        (string Key, string Label)[] tabs =
        {
            ("running", ClipboardHistoryPlugin.L($"正在运行 ({runningCount})", $"Running ({runningCount})")),
            ("installed", ClipboardHistoryPlugin.L($"已安装 ({installedCount})", $"Installed ({installedCount})")),
            ("blocked", ClipboardHistoryPlugin.L($"已屏蔽 ({blockedCount})", $"Blocked ({blockedCount})"))
        };

        Brush accent = GetBrush("ThemeAccent", "#0067C0");
        Brush activeBg = GetBrush("ThemeWindowBg", "#FFFFFF");
        Brush textSub = GetBrush("TextSecondary", "#475569");

        foreach ((string key, string label) in tabs)
        {
            bool active = _activeTab == key;
            var btn = new Button
            {
                Content = label,
                Padding = new Thickness(6, 5, 6, 5),
                Margin = new Thickness(1, 0, 1, 0),
                FontSize = 11.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = active ? accent : textSub,
                Background = active ? activeBg : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                _activeTab = key;
                RebuildTabs();
                RenderList();
            };
            _segTabsPanel.Children.Add(btn);
        }
    }

    private void RenderList()
    {
        _listPanel.Children.Clear();
        if (_isLoading)
        {
            var loadingStack = new StackPanel { Margin = new Thickness(0, 12, 0, 12) };
            loadingStack.Children.Add(new TextBlock
            {
                Text = ClipboardHistoryPlugin.L("正在后台扫描本机应用与高清图标…", "Scanning running & installed apps in background…"),
                FontSize = 12,
                Foreground = GetBrush("TextMuted", "#64748B"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 12)
            });
            for (int i = 0; i < 4; i++)
            {
                loadingStack.Children.Add(new Border
                {
                    Height = 46,
                    CornerRadius = new CornerRadius(6),
                    Background = GetBrush("ThemeInputBg", "#F1F5F9"),
                    Margin = new Thickness(0, 0, 0, 6),
                    Opacity = 0.85 - i * 0.14
                });
            }
            _listPanel.Children.Add(loadingStack);
            return;
        }
        string q = _searchBox.Text.Trim();

        IEnumerable<AppCandidate> seq = _activeTab switch
        {
            "running" => _catalog.Where(c => c.IsRunning),
            "installed" => _catalog.Where(c => c.IsInstalled),
            "blocked" => _catalog.Where(IsCandidateBlocked),
            _ => _catalog
        };

        if (q.Length > 0)
        {
            seq = seq.Where(c =>
                c.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        List<AppCandidate> items = seq.ToList();
        if (items.Count == 0)
        {
            string emptyMsg = _activeTab == "blocked"
                ? ClipboardHistoryPlugin.L("当前没有手动屏蔽的本机应用（常见密码管理器已默认静默保护）", "No custom blocked apps yet (common password managers are protected silently)")
                : ClipboardHistoryPlugin.L("未找到匹配软件，可点击左下角浏览本地 .exe", "No matching apps found. Browse a local .exe below.");
            _listPanel.Children.Add(new TextBlock
            {
                Text = emptyMsg,
                FontSize = 12,
                Foreground = GetBrush("TextMuted", "#64748B"),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16, 36, 16, 36)
            });
            return;
        }

        foreach (AppCandidate app in items)
        {
            _listPanel.Children.Add(BuildAppRow(app));
        }
    }

    private Border BuildAppRow(AppCandidate app)
    {
        bool blocked = IsCandidateBlocked(app);
        Brush borderNormal = GetBrush("BorderLight", "#E2E8F0");
        Brush danger = HexBrush("#DC2626");

        var row = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = blocked ? danger : borderNormal,
            Background = blocked ? HexBrush("#FEE2E2") : GetBrush("CardBg", "#FFFFFF"),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 5),
            Cursor = Cursors.Hand
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = GetBrush("ThemeInputBg", "#F1F5F9"),
            Margin = new Thickness(0, 0, 10, 0),
            ClipToBounds = true
        };
        if (app.Icon != null)
        {
            iconBox.Child = new Image { Source = app.Icon, Width = 20, Height = 20 };
        }
        else
        {
            iconBox.Child = new TextBlock
            {
                Text = string.IsNullOrEmpty(app.DisplayName) ? "?" : app.DisplayName[..1].ToUpperInvariant(),
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = GetBrush("ThemeAccent", "#0067C0"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        Grid.SetColumn(iconBox, 0);
        grid.Children.Add(iconBox);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = app.DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = blocked ? HexBrush("#991B1B") : GetBrush("TextMain", "#0F172A"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 250
        });
        if (app.IsRunning)
        {
            titleRow.Children.Add(new Ellipse
            {
                Width = 5,
                Height = 5,
                Fill = HexBrush("#10B981"),
                Margin = new Thickness(6, 0, 3, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            titleRow.Children.Add(new TextBlock
            {
                Text = ClipboardHistoryPlugin.L("运行中", "Running"),
                FontSize = 10,
                Foreground = HexBrush("#059669"),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        info.Children.Add(titleRow);
        info.Children.Add(new TextBlock
        {
            Text = app.ProcessName,
            FontSize = 11,
            Foreground = blocked ? HexBrush("#B91C1C") : GetBrush("TextMuted", "#64748B"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var toggleBg = new Border
        {
            Width = 34,
            Height = 19,
            CornerRadius = new CornerRadius(10),
            Background = blocked ? danger : HexBrush("#CBD5E1"),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Ellipse
            {
                Width = 15,
                Height = 15,
                Fill = Brushes.White,
                HorizontalAlignment = blocked ? HorizontalAlignment.Right : HorizontalAlignment.Left
            }
        };
        Grid.SetColumn(toggleBg, 2);
        grid.Children.Add(toggleBg);

        row.Child = grid;
        row.MouseLeftButtonDown += (_, _) =>
        {
            ToggleCandidate(app);
            RebuildTabs();
            RenderList();
        };
        return row;
    }

    private bool IsCandidateBlocked(AppCandidate app) =>
        _blockedTokens.Any(token => MatchesRule(app, token));

    private static bool MatchesRule(AppCandidate app, string rule)
    {
        string r = rule.Trim();
        string rNoExe = r.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? r[..^4] : r;
        string pNoExe = app.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? app.ProcessName[..^4]
            : app.ProcessName;

        return string.Equals(app.ProcessName, r, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(pNoExe, rNoExe, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(app.DisplayName, rNoExe, StringComparison.OrdinalIgnoreCase);
    }

    private void ToggleCandidate(AppCandidate app)
    {
        if (IsCandidateBlocked(app))
        {
            _blockedTokens.RemoveWhere(t => MatchesRule(app, t));
        }
        else
        {
            _blockedTokens.Add(app.ProcessName);
        }
    }

    private static BitmapSource? LoadIconFromPath(string? filePath, int iconIndex)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;

        // 1. 直接解码 .ico 文件（如 Discord、Electron/Squirrel 应用）
        if (filePath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using FileStream fs = File.OpenRead(filePath);
                var decoder = new IconBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                BitmapFrame? best = decoder.Frames
                    .OrderByDescending(f => f.PixelWidth <= 64 ? f.PixelWidth : 0)
                    .ThenBy(f => f.PixelWidth)
                    .FirstOrDefault();
                if (best != null)
                {
                    best.Freeze();
                    return best;
                }
            }
            catch { }
        }

        // 2. 通过 ExtractIconEx 提取指定索引图标（支持 .exe,0 / .dll,N）
        IntPtr[] large = new IntPtr[1];
        try
        {
            uint extracted = ExtractIconEx(filePath, iconIndex, large, null, 1);
            if (extracted > 0 && large[0] != IntPtr.Zero)
            {
                return ConvertHIconAndDestroy(large[0]);
            }
        }
        catch { }

        // 3. 回退 SHGetFileInfo（获取 Shell 高清大图标）
        try
        {
            var shfi = new SHFILEINFO();
            IntPtr res = SHGetFileInfo(filePath, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), ShgfiIcon | ShgfiLargeIcon);
            if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
            {
                return ConvertHIconAndDestroy(shfi.hIcon);
            }
        }
        catch { }

        // 4. 最终回退 ExtractAssociatedIcon
        ushort idx = 0;
        IntPtr hIcon = ExtractAssociatedIcon(IntPtr.Zero, filePath, ref idx);
        return hIcon != IntPtr.Zero ? ConvertHIconAndDestroy(hIcon) : null;
    }

    private static BitmapSource? ConvertHIconAndDestroy(IntPtr hIcon)
    {
        try
        {
            BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
        finally
        {
            _ = DestroyIcon(hIcon);
        }
    }

    private static Brush GetBrush(string resourceKey, string fallbackHex)
    {
        if (PluginTheme.TryResource(resourceKey) is Brush b) return b;
        return HexBrush(fallbackHex);
    }

    private static SolidColorBrush HexBrush(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractAssociatedIcon(IntPtr hInst, string lpIconPath, ref ushort lpiIcon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
