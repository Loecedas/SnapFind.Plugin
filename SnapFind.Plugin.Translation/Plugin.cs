using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SnapFind.Plugin.Abstractions;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace SnapFind.Plugin.Translation;

/// <summary>
/// 智能翻译插件入口：结果窗口内嵌译文区 + 独立翻译窗口 + 划词翻译气泡 + 设置区块 + 热键。
///
/// 组织方式（与 skill 骨架一致）：
/// 1. 所有可见文字走 <see cref="Loc.L"/> 单一出口，读取时按 host.Language 现算；
/// 2. 配置走 LoadPluginConfig / SavePluginConfig，开关改动即保存；
/// 3. 卡片里只留一行摘要 + 「设置」，开关与模型放在宿主风格弹窗里（SettingsDialog.cs）；
/// 4. 网络与语言逻辑在 TranslationCore.cs / Languages.cs，内嵌面板在 InlineTranslationPanel.cs，
///    独立窗口在 TranslationDialog.xaml，划词气泡在 SelectionBubble.cs。
///
/// 生命周期红线（见 skill result-panel.md / dialogs.md）：
/// <see cref="InitializeAsync"/> 只读配置与订阅语言；<see cref="ActivateAsync"/> 只注册热键。
/// 两条路径上绝不构造 Window / Dialog、不 Show、不抢焦点——UI 只在用户动作
/// （点卡片按钮、按热键）之后创建。
/// </summary>
public sealed class TranslationPlugin : IPlugin, IUiContribution
{
    /// <summary>
    /// 运行时版本号（去掉了 +hash）。直接读程序集里的 InformationalVersion，
    /// 这样界面上显示的永远是**真正加载的那份 DLL** 的版本，而不是某一处写死的字串。
    /// </summary>
    internal static string VersionText
    {
        get
        {
            try
            {
                var attr = typeof(TranslationPlugin).Assembly
                    .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>();
                string value = attr?.InformationalVersion ?? "";
                int cut = value.IndexOf('+');
                if (cut > 0) value = value[..cut];
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            catch { }
            return "?";
        }
    }

    private const string PluginId = "SnapFind.Plugin.Translation";
    private const string HotkeyOpenTranslator = "open-translator";
    private const string HotkeyTranslateSelection = "translate-selection";
    private const string DefaultOpenGesture = "Control,Alt,Shift,T";
    // 划词翻译默认不绑键：它会模拟 Ctrl+C 并短暂接管剪贴板，默认键被占用时用户只会看到「按了没反应」。
    private const string DefaultSelectionGesture = "";
    private const string LegacyOpenGesture = "Control,Alt,T";

    private IHostServices _host = null!;
    private PluginConfig _config = new();
    private IDisposable? _languageSubscription;
    private readonly List<Action> _textUpdaters = new();
    private readonly Dictionary<string, IHotkeyHandle?> _hotkeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>每个热键 id 的回调，句柄丢失时用它补注册（改键前注册失败过的情况）。</summary>
    private readonly Dictionary<string, Action> _hotkeyCallbacks = new(StringComparer.OrdinalIgnoreCase);
    private Window? _translatorWindow;
    private SelectionBubble? _selectionBubble;

    public PluginManifest Manifest { get; } = new()
    {
        Id = PluginId,
        Name = "智能翻译",
        NameEn = "Smart Translate",
        Version = "1.2.0",
        Description = "联网多引擎翻译助手：支持识别结果就地翻译、划词气泡与独立翻译窗，内置哔哩哔哩 / Edge 并支持多 AI 模型并行对照（DeepSeek、Kimi、智谱、OpenAI、Gemini、OpenRouter、xAI、ZenMux 及无限自定义 OpenAI 兼容接口）。",
        DescriptionEn = "Multi-engine online translator with inline OCR panel, selection bubble, and standalone window: Bilibili, Edge, and parallel multi-AI translation (DeepSeek, Kimi, Zhipu, OpenAI, Gemini, OpenRouter, xAI, ZenMux, and unlimited custom OpenAI-compatible endpoints).",
        Author = "SnapFind Community",
        ApiVersion = 2,
        Entry = "SnapFind.Plugin.Translation.dll",
        EntryType = "SnapFind.Plugin.Translation.TranslationPlugin",
        Permissions = new List<string> { "network", "config", "hotkey", "clipboard" },
        Features = new List<string> { "结果窗口内嵌译文", "划词翻译气泡", "哔哩哔哩 Index-Translate", "微软 Edge 翻译", "繁简互转" },
        FeaturesEn = new List<string>
        {
            "Inline translation in the result window",
            "Selection-translation bubble",
            "Bilibili Index-Translate",
            "Microsoft Edge translation",
            "Traditional/Simplified conversion"
        },
        Hotkeys = new List<PluginHotkeyDeclaration>
        {
            new()
            {
                Id = HotkeyOpenTranslator,
                Default = DefaultOpenGesture,
                Description = "打开翻译窗口",
                DescriptionEn = "Open translator"
            },
            new()
            {
                Id = HotkeyTranslateSelection,
                Default = DefaultSelectionGesture,
                Description = "划词翻译",
                DescriptionEn = "Translate selection"
            }
        }
    };

    // ───────────────────────────── 生命周期 ─────────────────────────────

    public Task InitializeAsync(IHostServices host)
    {
        _host = host;
        _config = host.LoadPluginConfig<PluginConfig>() ?? new PluginConfig();

        // 老配置里存的是旧默认键（Control,Alt,T）：本机实测被其它软件占用，
        // 升到 1.3.0 时迁移到新默认，避免用户升完仍然看到「未注册（冲突）」。
        if (string.Equals(_config.OpenTranslatorHotkey, LegacyOpenGesture, StringComparison.OrdinalIgnoreCase))
        {
            _config.OpenTranslatorHotkey = DefaultOpenGesture;
            try { host.SavePluginConfig(_config); } catch { }
        }

        _config.EnsureNormalized(host);
        SeedSettingsIfEmpty(host);
        SyncConfigFromHost();
        _config.EnsureNormalized(host);

        // 只在初始化读配置、订阅语言：不注册热键、不建窗口（宿主会同步等本方法返回）。
        _languageSubscription = host.OnLanguageChanged(_ => RefreshTexts());

        // 升级后第一次启动：弹一条通知报版本，之后再启动就安静了。
        // 目的是让你一眼分辨“到底装没装、加载的是哪一版”。
        if (!string.Equals(_config.LastLoadNotice, VersionText, StringComparison.Ordinal))
        {
            _config.LastLoadNotice = VersionText;
            try { host.SavePluginConfig(_config); } catch { }
            try
            {
                host.ShowNotification(
                    Loc.L(host, $"智能翻译 v{VersionText} 已加载", $"Smart Translate v{VersionText} loaded"),
                    Loc.L(host, "「设置 → 扩展插件」里可管理", "Manage it in Settings → Plugins"));
            }
            catch { }
        }

        host.Log($"Translation plugin v{VersionText} initialized (bilibili={_config.UseBilibili}, edge={_config.UseMicrosoftEdge}, model={_config.BilibiliModel})");
        return Task.CompletedTask;
    }

    public Task ActivateAsync()
    {
        // 只做注册与资源准备：这里不构造任何 Window/Dialog，不 Show，不抢焦点。
        // 宿主保存热键后走「只重绑热键、不重新激活」的路径，即便重跑激活也不会弹出 UI。
        RegisterHotkey(HotkeyOpenTranslator, _config.OpenTranslatorHotkey, OnOpenTranslator);
        RegisterHotkey(HotkeyTranslateSelection, _config.SelectionTranslateHotkey, OnTranslateSelection);
        return Task.CompletedTask;
    }

    public Task DeactivateAsync()
    {
        DisposeHotkeys();
        CloseTranslatorWindow();
        CloseSelectionBubble();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _languageSubscription?.Dispose();
        _languageSubscription = null;
        DisposeHotkeys();
        CloseSelectionBubble();
    }

    private void RefreshTexts()
    {
        foreach (Action update in _textUpdaters)
        {
            try { update(); } catch { }
        }
    }

    private void CloseTranslatorWindow()
    {
        try
        {
            _host?.RunOnUiThread(() =>
            {
                Window? window = _translatorWindow;
                _translatorWindow = null;
                if (window != null)
                {
                    try { window.Close(); } catch { }
                }
            });
        }
        catch { }
    }

    private void CloseSelectionBubble()
    {
        try
        {
            _host?.RunOnUiThread(() =>
            {
                SelectionBubble? bubble = _selectionBubble;
                _selectionBubble = null;
                if (bubble != null)
                {
                    try { bubble.Close(); } catch { }
                }
            });
        }
        catch { }
    }

    // ─────────────── 能力一：结果窗口内嵌译文区（识别框下方） ───────────────

    // 宿主把这块塞进结果窗口的 OcrTransPanel；点「翻译」按钮是切换它的可见性，
    // 面板第一次可见时自己读识别框文本并翻一次，不再弹独立窗口。
    FrameworkElement? IUiContribution.CreateOcrPanel(WpfTextBox resultTextBox)
    {
        _config.EnsureNormalized(_host);
        if (!_config.HasAnyActiveEngine()) return null;
        return new InlineTranslationPanel(_host, resultTextBox, () => _config, text => OpenTranslatorWindow(text, null));
    }

    // ─────────────────────── 能力二：托盘热键 → 独立翻译窗口 ───────────────────────

    private async void OnOpenTranslator()
    {
        // 打开翻译窗口不读剪贴板：用户只是要一个空白面板自己输入/粘贴。
        // 读剪贴板会让人以为工具擅自复制了内容，也会把旧内容带进新窗口。
        await Task.CompletedTask;
        if (_translatorWindow is TranslationDialog existing && existing.IsLoaded)
        {
            existing.Close();
            return;
        }

        OpenTranslatorWindow(string.Empty, null);
    }

    private void OpenTranslatorWindow(string text, Window? owner)
    {
        if (_translatorWindow is TranslationDialog existing && existing.IsLoaded)
        {
            // 空文本 = 只是再次唤出窗口：保留用户已经输入的内容，不要清空。
            if (!string.IsNullOrWhiteSpace(text)) existing.Prefill(text);
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        SyncConfigFromHost();
        _config.EnsureNormalized(_host);
        var dialog = new TranslationDialog(_host, _config, () => NewRequest());
        if (owner != null && owner.IsVisible) dialog.Owner = owner;
        dialog.Closed += (_, _) => _translatorWindow = null;
        _translatorWindow = dialog;
        dialog.Prefill(text);
        dialog.Show();
        dialog.Activate();
    }

    private TranslationRequest NewRequest()
    {
        SyncConfigFromHost();
        _config.EnsureNormalized(_host);
        return _config.BuildWindowRequest(_host, string.Empty, Languages.AutoCode, Languages.AutoCode, autoOnly: true);
    }

    private TranslationRequest NewBubbleRequest(string text)
    {
        SyncConfigFromHost();
        _config.EnsureNormalized(_host);
        return _config.BuildBubbleRequest(_host, text);
    }

    private void SeedSettingsIfEmpty(IHostServices host)
    {
        try
        {
            if (host.GetSetting<bool?>("useBilibili") == null) host.SetSetting("useBilibili", _config.UseBilibili);
            if (host.GetSetting<string>("bilibiliModel") == null) host.SetSetting("bilibiliModel", _config.BilibiliModel);
            if (host.GetSetting<bool?>("useMicrosoftEdge") == null) host.SetSetting("useMicrosoftEdge", _config.UseMicrosoftEdge);
            if (host.GetSetting<bool?>("bubbleShowSource") == null) host.SetSetting("bubbleShowSource", _config.BubbleShowSource);
            if (host.GetSetting<bool?>("clipboardFallback") == null) host.SetSetting("clipboardFallback", _config.ClipboardFallback);
            if (host.GetSetting<string>("open-translator") == null) host.SetSetting("open-translator", _config.OpenTranslatorHotkey ?? DefaultOpenGesture);
            if (host.GetSetting<string>("translate-selection") == null) host.SetSetting("translate-selection", _config.SelectionTranslateHotkey ?? "");
        }
        catch { }
    }

    private void SyncConfigFromHost()
    {
        try
        {
            _config.UseBilibili = _host.GetSetting<bool?>("useBilibili") ?? _config.UseBilibili;
            string? model = _host.GetSetting<string>("bilibiliModel");
            if (!string.IsNullOrWhiteSpace(model)) _config.BilibiliModel = model;
            _config.UseMicrosoftEdge = _host.GetSetting<bool?>("useMicrosoftEdge") ?? _config.UseMicrosoftEdge;
            _config.BubbleShowSource = _host.GetSetting<bool?>("bubbleShowSource") ?? _config.BubbleShowSource;
            _config.ClipboardFallback = _host.GetSetting<bool?>("clipboardFallback") ?? _config.ClipboardFallback;
        }
        catch { }
    }

    // ─────────────────────── 能力三：划词翻译 → 光标附近气泡 ───────────────────────

    private async void OnTranslateSelection()
    {
        SyncConfigFromHost();
        // 主路径：后台 STA 线程带超时读取 UI Automation 选区，防止 Chrome/Electron 等大窗口同步阻塞 UI 线程 3~5 秒。
        (string? selection, Rect? bounds) = await ReadSelectionWithTimeoutAsync(750);
        if (!string.IsNullOrWhiteSpace(selection))
        {
            _host.Log($"Selection translate: captured {selection.Length} chars via UIA.");
            _host.RunOnUiThread(() => ShowSelectionBubble(selection.Trim(), bounds));
            return;
        }

        // 兼容模式（默认关闭）：老式程序 UIA 读不到时，才退回「模拟 Ctrl+C + 读剪贴板」。
        if (!_config.ClipboardFallback)
        {
            _host.Log("Selection translate: UIA found no selection; clipboard fallback disabled.", LogLevel.Warn);
            try
            {
                _host.ShowNotification(
                    Loc.L(_host, "读不到选中文本", "No readable selection"),
                    Loc.L(_host, "当前程序不向系统暴露选区。可在插件设置里打开「兼容模式」，或把文字复制到翻译窗口。",
                        "This app does not expose its selection. Enable Compatibility mode in plugin settings, or paste into the translator."));
            }
            catch { }
            return;
        }

        // 兼容模式：在 UI 线程拍剪贴板快照（文本 / 图片 / 文件都备份）并清空，取完原样恢复。
        // 先清空再模拟 Ctrl+C，确保即使选区内容与原剪贴板文本完全一致也能检测到变化。
        DataObject? snapshot = null;
        _host.RunOnUiThread(() =>
        {
            snapshot = TrySnapshotClipboard();
            if (snapshot != null)
            {
                try { System.Windows.Clipboard.Clear(); } catch { }
            }
        });
        if (snapshot == null)
        {
            _host.Log("Selection translate skipped: clipboard could not be snapshotted.", LogLevel.Warn);
            try
            {
                _host.ShowNotification(
                    Loc.L(_host, "划词翻译已跳过", "Selection translate skipped"),
                    Loc.L(_host, "剪贴板正被其他程序占用，暂时无法安全读取选区。稍后再试，或改用「打开翻译窗口」。",
                            "The clipboard is busy; the selection could not be read safely. Try again, or use Open translator."));
            }
            catch { }
            return;
        }

        // 先等用户松开热键里的 Ctrl/Alt/Shift，再复制；复制不是瞬间完成，要轮询剪贴板变化。
        await SelectionGrab.WaitForModifiersReleasedAsync();
        SelectionGrab.SimulateCopy();

        string selected = string.Empty;
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(60);
            string probe = await ReadClipboardAsync();
            if (!string.IsNullOrWhiteSpace(probe))
            {
                selected = probe;
                break;
            }
        }
        _host.RunOnUiThread(() => RestoreClipboardSnapshot(snapshot));

        if (string.IsNullOrWhiteSpace(selected))
        {
            _host.Log("Selection translate: no selected text (clipboard unchanged).", LogLevel.Warn);
            try
            {
                _host.ShowNotification(
                    Loc.L(_host, "没有选中文本", "Nothing selected"),
                    Loc.L(_host, "先选中要翻译的文字，再按划词翻译快捷键。", "Select some text first, then press the selection hotkey."));
            }
            catch { }
            return;
        }

        _host.Log($"Selection translate: captured {selected.Length} chars via clipboard fallback.");
        _host.RunOnUiThread(() => ShowSelectionBubble(selected.Trim(), null));
    }

    private static async Task<(string? Text, Rect? Bounds)> ReadSelectionWithTimeoutAsync(int timeoutMs)
    {
        var tcs = new TaskCompletionSource<(string? Text, Rect? Bounds)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                string? text = SelectionReader.TryReadSelection();
                Rect? bounds = !string.IsNullOrWhiteSpace(text) ? SelectionReader.TryReadSelectionBounds() : null;
                tcs.TrySetResult((text, bounds));
            }
            catch
            {
                tcs.TrySetResult((null, null));
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();

        Task completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        return ReferenceEquals(completed, tcs.Task) ? await tcs.Task : (null, null);
    }

    private void ShowSelectionBubble(string text, System.Windows.Rect? selectionBounds)
    {
        CloseSelectionBubble();
        var bubble = new SelectionBubble(_host, _config, NewBubbleRequest(text), text, selectionBounds, t => OpenTranslatorWindow(t, null));
        bubble.Closed += (_, _) =>
        {
            if (ReferenceEquals(_selectionBubble, bubble)) _selectionBubble = null;
        };
        _selectionBubble = bubble;
        // 不在这里 Show：气泡自己 Present() 会**立刻**显形（骨架），不等译文。
        bubble.Present();
    }

    /// <summary>快照剪贴板里的文本 / 图片 / 文件；拿不到（被占用）返回 null。</summary>
    private static DataObject? TrySnapshotClipboard()
    {
        try
        {
            var snapshot = new DataObject();
            if (System.Windows.Clipboard.ContainsText()) snapshot.SetText(System.Windows.Clipboard.GetText());
            if (System.Windows.Clipboard.ContainsImage()) snapshot.SetImage(System.Windows.Clipboard.GetImage());
            if (System.Windows.Clipboard.ContainsFileDropList()) snapshot.SetFileDropList(System.Windows.Clipboard.GetFileDropList());
            if (System.Windows.Clipboard.ContainsAudio())
            {
                Stream? audio = System.Windows.Clipboard.GetAudioStream();
                if (audio != null) snapshot.SetData(DataFormats.WaveAudio, audio);
            }
            return snapshot;
        }
        catch
        {
            // 剪贴板被别的进程锁住：这次不碰它。
            return null;
        }
    }

    /// <summary>把快照原样放回剪贴板（文本 / 图片 / 文件都不丢）。</summary>
    private static void RestoreClipboardSnapshot(DataObject snapshot)
    {
        try { System.Windows.Clipboard.SetDataObject(snapshot, true); } catch { }
    }

    private async Task<string> ReadClipboardAsync()
    {
        try
        {
            if (_host.Commands != null)
            {
                string? cmdText = await _host.Commands.GetClipboardTextAsync();
                if (!string.IsNullOrEmpty(cmdText)) return cmdText;
            }
            string wpfText = string.Empty;
            _host.RunOnUiThread(() =>
            {
                try
                {
                    if (System.Windows.Clipboard.ContainsText())
                        wpfText = System.Windows.Clipboard.GetText();
                }
                catch { }
            });
            return wpfText;
        }
        catch (Exception ex)
        {
            _host.Log("Clipboard read failed: " + ex.Message, LogLevel.Warn);
        }
        return string.Empty;
    }

    // ─────────────────────── 能力：设置区块（卡片内 3 行） ───────────────────────

    // 卡片正文不再放任何插件自绘内容：只保留宿主渲染的「描述 + 权限」，
    // 设置入口由宿主操作栏的「设置」按钮通过 ShowSettingsDialog 打开。
    FrameworkElement? IUiContribution.CreateSettingsSection() => null;

    bool IUiContribution.HasSettingsDialog => true;

    FrameworkElement? IUiContribution.CreateSettingsDialogContent() =>
        new SettingsPanel(_host, this, _config, SaveConfig);

    private void SaveConfig()
    {
        _config.SyncLegacyFlags();
        try { _host.SavePluginConfig(_config); } catch { }
        try
        {
            _host.SetSetting("useBilibili", _config.UseBilibili);
            _host.SetSetting("bilibiliModel", _config.BilibiliModel);
            _host.SetSetting("useMicrosoftEdge", _config.UseMicrosoftEdge);
            _host.SetSetting("bubbleShowSource", _config.BubbleShowSource);
            _host.SetSetting("clipboardFallback", _config.ClipboardFallback);
        }
        catch { }
    }

    void IUiContribution.ShowSettingsDialog() { }
    private object? TryResource(object key) => Application.Current?.TryFindResource(key);

    // ───────────────────────────── 热键契约 ─────────────────────────────

    private void RegisterHotkey(string id, string? configured, Action callback)
    {
        _hotkeyCallbacks[id] = callback;
        string gesture = configured ?? "";

        // 空手势 = 用户明确清除了绑定（或还没绑）：不注册，也不拿默认键偷偷占一个。
        if (string.IsNullOrWhiteSpace(gesture))
        {
            _host.Log($"Hotkey '{id}' is not bound — skipped.");
            _hotkeys[id] = null;
            return;
        }

        if (!HotkeyGesture.TryParse(gesture, out HotkeyGesture parsed, out string parseError))
        {
            // 配置里的字符串解析不了（手改坏了）：不注册，也不改写配置。
            _host.Log($"Hotkey '{id}' invalid ('{gesture}'): {parseError}", LogLevel.Warn);
            _hotkeys[id] = null;
            return;
        }

        // 只注册用户实际选的那一个键。
        // v1.6.x 会在失败时偷偷试备用键并把结果写回配置，结果是「设置里写着 Ctrl+Alt+Shift+T，
        // 实际生效的却是另一个键」——用户只会看到「热键没反应」。现在要么真的注上，要么明说。
        IHotkeyHandle? handle = _host.RegisterHotkeyEx(id, parsed.ToString(), callback);
        _hotkeys[id] = handle;

        if (handle == null)
        {
            _host.Log($"Hotkey '{id}' ({parsed}) was not registered by the host.", LogLevel.Warn);
            NotifyHotkeyProblemOnce(id, parsed.ToString());
            return;
        }

        // 宿主把插件热键的 RegisterHotKey 排到了 UI 线程队列（插件激活在后台线程，同步调会死锁），
        // 所以这里的返回値只代表「已排队」。真正的 Win32 结果过一会儿才看得到。
        VerifyHotkeyLater(id, handle);
    }

    /// <summary>延时核实热键是否真的注上了；没注上就直说，不自作主张换键。</summary>
    private void VerifyHotkeyLater(string id, IHotkeyHandle handle)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
                if (handle.IsRegistered) return;
                if (!_hotkeys.TryGetValue(id, out IHotkeyHandle? current) || !ReferenceEquals(current, handle)) return;

                _host.Log($"Hotkey '{id}' ({handle.Gesture}) did not take effect — likely taken by another app.", LogLevel.Warn);
                NotifyHotkeyProblemOnce(id, handle.Gesture);
            }
            catch (Exception ex)
            {
                _host.Log("hotkey verify failed: " + ex.Message, LogLevel.Debug);
            }
        });
    }

    private readonly HashSet<string> _hotkeyNoticeShown = new(StringComparer.OrdinalIgnoreCase);

    private void NotifyHotkeyProblemOnce(string id, string gestured)
    {
        if (!_hotkeyNoticeShown.Add(id)) return;
        // 通知里的写法必须和设置页一致（Ctrl + Alt + Shift + T），
        // 否则用户会看到「通知里一个键、设置里另一个键」。
        string display = FormatGestureForUser(gestured);
        try
        {
            // 托盘气泡的宽度是宿主的（系统气球提示），写长了会被截掉——
            // 所以第一段只给「手势 + 被占用」，其余引导放在插件设置里。
            _host.ShowNotification(
                Loc.L(_host, "翻译热键未生效", "Translation hotkey inactive"),
                Loc.L(_host, $"{display} 被占用，换一个", $"{display} is taken — pick another"));
        }
        catch { }
    }

    /// <summary>把 "Control,Alt,Shift,T" 变成用户看到的 "Ctrl + Alt + Shift + T"。</summary>
    internal static string FormatGestureForUser(string? gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return "";
        string[] parts = gesture!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i] switch
            {
                "Control" => "Ctrl",
                "Windows" => "Win",
                _ => parts[i]
            };
        }
        return string.Join(" + ", parts);
    }

    private void DisposeHotkeys()
    {
        foreach (IHotkeyHandle? handle in _hotkeys.Values)
        {
            try { handle?.Dispose(); } catch { }
        }
        _hotkeys.Clear();
        _hotkeyCallbacks.Clear();
    }

    public IReadOnlyList<PluginHotkeyBinding> GetHotkeys() => new[]
    {
        Bind(HotkeyOpenTranslator, _config.OpenTranslatorHotkey),
        Bind(HotkeyTranslateSelection, _config.SelectionTranslateHotkey)
    };

    private PluginHotkeyBinding Bind(string id, string? configured)
    {
        _hotkeys.TryGetValue(id, out IHotkeyHandle? handle);
        return new PluginHotkeyBinding
        {
            Id = id,
            Gesture = handle?.Gesture ?? configured ?? "",
            IsRegistered = handle?.IsRegistered == true
        };
    }

    public bool TryRebindHotkey(string id, string gesture) => TryRebindHotkey(id, gesture, out _);

    /// <summary>
    /// 重绑热键。<paramref name="failure"/> 用来区分「解析不了」「被占用」「没有回调」——
    /// 设置弹窗按它给不同的提示，不再一律说“被占用了”。
    /// </summary>
    public bool TryRebindHotkey(string id, string gesture, out HotkeyRebindFailure failure)
    {
        failure = HotkeyRebindFailure.None;
        string? configKey =
            string.Equals(id, HotkeyOpenTranslator, StringComparison.OrdinalIgnoreCase) ? nameof(PluginConfig.OpenTranslatorHotkey) :
            string.Equals(id, HotkeyTranslateSelection, StringComparison.OrdinalIgnoreCase) ? nameof(PluginConfig.SelectionTranslateHotkey) :
            null;
        if (configKey == null)
        {
            failure = HotkeyRebindFailure.UnknownId;
            return false;
        }

        if (!HotkeyGesture.TryParse(gesture, out HotkeyGesture parsed, out _))
        {
            failure = HotkeyRebindFailure.InvalidGesture;
            return false;
        }
        string canonical = parsed.ToString();

        // 生效中的句柄要真的重注册；句柄缺失（首次注册就失败过）就补注册一次，
        // 拿不到句柄一律算失败——绝不能在没真正注册的情况下写盘并回报成功。
        IHotkeyHandle? handle;
        _hotkeys.TryGetValue(id, out handle);
        if (handle == null)
        {
            Action? callback = _hotkeyCallbacks.TryGetValue(id, out Action? cb) ? cb : null;
            if (callback == null)
            {
                failure = HotkeyRebindFailure.NoCallback;
                return false;
            }
            handle = _host.RegisterHotkeyEx(id, canonical, callback);
            if (handle == null || !handle.IsRegistered)
            {
                failure = HotkeyRebindFailure.RegistrationFailed;
                return false;
            }
            _hotkeys[id] = handle;
        }
        else if (!handle.TryRebind(canonical))
        {
            failure = HotkeyRebindFailure.RegistrationFailed;
            return false;
        }

        // 读-改-写：只更新被改的那一条，另一条配置原样保留。
        if (configKey == nameof(PluginConfig.OpenTranslatorHotkey))
        {
            _config.OpenTranslatorHotkey = canonical;
        }
        else
        {
            _config.SelectionTranslateHotkey = canonical;
        }
        _host.SavePluginConfig(_config);
        return true;
    }

    /// <summary>
    /// 清除绑定：注销句柄、配置置空并落盘。配置为空即「未绑定」，
    /// 下次 Activate 不会再注册（RegisterHotkey 不再回退到默认键）。
    /// </summary>
    public bool ClearHotkey(string id)
    {
        string? configKey =
            string.Equals(id, HotkeyOpenTranslator, StringComparison.OrdinalIgnoreCase) ? nameof(PluginConfig.OpenTranslatorHotkey) :
            string.Equals(id, HotkeyTranslateSelection, StringComparison.OrdinalIgnoreCase) ? nameof(PluginConfig.SelectionTranslateHotkey) :
            null;
        if (configKey == null) return false;

        if (_hotkeys.TryGetValue(id, out IHotkeyHandle? handle))
        {
            try { handle?.Dispose(); } catch { }
            _hotkeys.Remove(id);
        }

        if (configKey == nameof(PluginConfig.OpenTranslatorHotkey))
        {
            _config.OpenTranslatorHotkey = "";
        }
        else
        {
            _config.SelectionTranslateHotkey = "";
        }

        try
        {
            _host.SavePluginConfig(_config);
            return true;
        }
        catch (Exception ex)
        {
            _host.Log("Clear hotkey failed: " + ex.Message, LogLevel.Warn);
            return false;
        }
    }

    // v1 旧式单热键路径，与同一个配置项联动。
    public string CurrentHotkeyModifiers =>
        HotkeyGesture.TryParse(_config.OpenTranslatorHotkey, out HotkeyGesture parsed, out _)
            ? parsed.Modifiers
            : "";

    public string CurrentHotkeyKey =>
        HotkeyGesture.TryParse(_config.OpenTranslatorHotkey, out HotkeyGesture parsed, out _)
            ? parsed.Key
            : "";

    public bool TrySetHotkey(string modifiers, string key)
        => TryRebindHotkey(HotkeyOpenTranslator,
            string.IsNullOrWhiteSpace(modifiers) ? key : modifiers + "," + key);
}

/// <summary>改键失败的原因：设置弹窗按它给不同提示，不再一律说“被占用了”。</summary>
public enum HotkeyRebindFailure
{
    None,
    UnknownId,
    InvalidGesture,
    NoCallback,
    RegistrationFailed
}

/// <summary>插件配置：两条通道的开关、哔哩哔哩模型、两条热键。</summary>
public sealed class PluginConfig
{
    /// <summary>哔哩哔哩 Index-Translate 通道（新装默认开启）。</summary>
    public bool UseBilibili { get; set; } = true;

    /// <summary>微软 Edge 在线翻译通道（新装默认关闭，可与上一项同时开启）。</summary>
    public bool UseMicrosoftEdge { get; set; } = false;

    /// <summary>哔哩哔哩模型 id：Index-Translate-2B / 9B / 35B-A3B。</summary>
    public string BilibiliModel { get; set; } = TranslationModels.Default;

    /// <summary>打开翻译窗口的热键，改键结果由插件自己持久化。</summary>
    public string OpenTranslatorHotkey { get; set; } = "Control,Alt,Shift,T";

    /// <summary>划词气泡默认展开「原文」对照（默认收起）。</summary>
    public bool BubbleShowSource { get; set; } = false;

    /// <summary>划词翻译的热键，改键结果由插件自己持久化。</summary>
    public string SelectionTranslateHotkey { get; set; } = "";

    /// <summary>上次启动时通知过的版本号（升级后只提示一次）。</summary>
    public string LastLoadNotice { get; set; } = "";

    /// <summary>
    /// 兼容模式：用「模拟 Ctrl+C + 读剪贴板」取选中文本。
    /// 默认关闭——主路径是 UI Automation 直接读选区，不碰剪贴板；
    /// 只有 UIA 读不到的程序（部分老式 Win32 / 游戏内文本）才需要打开它。
    /// 注意：打开后会真的读写一次系统剪贴板（Win+V 历史里会留痕）。
    /// </summary>
    public bool ClipboardFallback { get; set; } = false;

    /// <summary>启用自定义 OpenAI 兼容 AI 翻译通道。</summary>
    public bool UseCustomAi { get; set; } = false;

    /// <summary>服务商预设 ID（deepseek / kimi / zhipu / openai / gemini / openrouter / custom）。</summary>
    public string AiProviderId { get; set; } = AiProviders.DefaultProviderId;

    /// <summary>OpenAI 兼容 API Base URL（留空时回退预设官方地址）。</summary>
    public string AiBaseUrl { get; set; } = "https://api.deepseek.com/v1";

    /// <summary>DPAPI 加密后的 API Key（以 dpapi: 为前缀）。</summary>
    public string AiApiKeyProtected { get; set; } = "";

    /// <summary>模型 ID（可从 /models 自动拉取选择，也可手动输入）。</summary>
    public string AiModel { get; set; } = "deepseek-chat";

    /// <summary>可选自定义翻译提示词。</summary>
    public string AiSystemPrompt { get; set; } = "";

    public string GetDecryptedAiApiKey() => AiSecretStore.Unprotect(AiApiKeyProtected);

    public void SetAiApiKey(string? plainKey) => AiApiKeyProtected = AiSecretStore.Protect(plainKey);

    public string GetEffectiveAiShortName(IHostServices? host)
    {
        AiProviderPreset preset = AiProviders.Find(AiProviderId);
        return preset.ShortName(Loc.IsEnglish(host));
    }

    public string GetEffectiveAiLabel(IHostServices? host)
    {
        string name = GetEffectiveAiShortName(host);
        return string.IsNullOrWhiteSpace(AiModel) ? name : $"{name} · {AiModel}";
    }

    /// <summary>v1.3 按服务商维度的凭据列表（预设单例 + 自定义 OpenAI 兼容支持无限命名实例）。</summary>
    public List<AiProviderAccount> AiProvidersList { get; set; } = new();

    /// <summary>v1.3 统一有序翻译引擎队列（内置 + 已勾选的 AI 模型，首位为主译文）。</summary>
    public List<TranslationEngineItem> Engines { get; set; } = new();

    /// <summary>自定义提供商自增序号。</summary>
    public int CustomProviderSeq { get; set; } = 1;

    public const string BilibiliEngineId = "builtin:bilibili";
    public const string EdgeEngineId = "builtin:edge";

    public static string MakeAiEngineId(string providerUid, string model) => $"ai:{providerUid}:{model}";

    /// <summary>兼容 v1.2.x 旧配置平滑迁移到 v1.3 多服务商多引擎结构。</summary>
    public void EnsureNormalized(IHostServices? host = null)
    {
        AiProvidersList ??= new List<AiProviderAccount>();
        Engines ??= new List<TranslationEngineItem>();

        if (Engines.Count == 0)
        {
            // 1) 迁移旧版单 AI 配置（如果用户配过 Key 或打开过开关）
            if (UseCustomAi || !string.IsNullOrWhiteSpace(AiApiKeyProtected))
            {
                AiProviderPreset preset = AiProviders.Find(AiProviderId);
                bool isCustom = string.Equals(preset.Id, AiProviders.CustomId, StringComparison.OrdinalIgnoreCase);
                string uid = isCustom ? $"custom-{Math.Max(1, CustomProviderSeq++)}" : preset.Id;
                string model = string.IsNullOrWhiteSpace(AiModel) ? preset.DefaultModel : AiModel.Trim();
                var models = new List<string>(preset.SuggestedModels);
                if (!string.IsNullOrWhiteSpace(model) && !models.Contains(model, StringComparer.OrdinalIgnoreCase))
                    models.Insert(0, model);

                AiProvidersList.Add(new AiProviderAccount
                {
                    Uid = uid,
                    PresetId = preset.Id,
                    DisplayName = preset.DisplayName(Loc.IsEnglish(host)),
                    AccentHex = preset.AccentHex,
                    BaseUrl = string.IsNullOrWhiteSpace(AiBaseUrl) ? preset.DefaultBaseUrl : AiBaseUrl.Trim(),
                    ApiKeyProtected = AiApiKeyProtected ?? "",
                    CachedModels = models
                });

                if (!string.IsNullOrWhiteSpace(model))
                {
                    Engines.Add(new TranslationEngineItem
                    {
                        Id = MakeAiEngineId(uid, model),
                        Kind = TranslationProviderKind.CustomAi,
                        ProviderUid = uid,
                        Model = model,
                        Trigger = "auto",
                        InWindow = true,
                        InBubble = true
                    });
                }
            }

            // 2) 内置哔哩哔哩与 Edge
            Engines.Add(new TranslationEngineItem
            {
                Id = BilibiliEngineId,
                Kind = TranslationProviderKind.Bilibili,
                Trigger = "auto",
                InWindow = UseBilibili,
                InBubble = UseBilibili
            });
            Engines.Add(new TranslationEngineItem
            {
                Id = EdgeEngineId,
                Kind = TranslationProviderKind.MicrosoftEdge,
                Trigger = "ondemand",
                InWindow = UseMicrosoftEdge,
                InBubble = UseMicrosoftEdge
            });
        }

        // 确保内置两项始终存在（用户可停用，但不会丢失）
        if (!Engines.Any(e => string.Equals(e.Id, BilibiliEngineId, StringComparison.OrdinalIgnoreCase)))
        {
            Engines.Add(new TranslationEngineItem
            {
                Id = BilibiliEngineId,
                Kind = TranslationProviderKind.Bilibili,
                Trigger = "auto",
                InWindow = UseBilibili,
                InBubble = UseBilibili
            });
        }
        if (!Engines.Any(e => string.Equals(e.Id, EdgeEngineId, StringComparison.OrdinalIgnoreCase)))
        {
            Engines.Add(new TranslationEngineItem
            {
                Id = EdgeEngineId,
                Kind = TranslationProviderKind.MicrosoftEdge,
                Trigger = "ondemand",
                InWindow = UseMicrosoftEdge,
                InBubble = UseMicrosoftEdge
            });
        }

        // 清理已删除服务商的孤儿 AI 引擎
        var validUids = new HashSet<string>(AiProvidersList.Select(p => p.Uid), StringComparer.OrdinalIgnoreCase);
        Engines.RemoveAll(e => e.Kind == TranslationProviderKind.CustomAi && !validUids.Contains(e.ProviderUid));

        SyncLegacyFlags();
    }

    public void SyncLegacyFlags()
    {
        TranslationEngineItem? bili = Engines.FirstOrDefault(e => e.Kind == TranslationProviderKind.Bilibili);
        if (bili != null) UseBilibili = bili.InWindow || bili.InBubble;

        TranslationEngineItem? edge = Engines.FirstOrDefault(e => e.Kind == TranslationProviderKind.MicrosoftEdge);
        if (edge != null) UseMicrosoftEdge = edge.InWindow || edge.InBubble;
    }

    public bool IsEngineUsable(TranslationEngineItem eng) =>
        eng.Kind != TranslationProviderKind.CustomAi || UseCustomAi;

    public bool HasAnyActiveEngine() =>
        Engines.Any(e => IsEngineUsable(e) && (e.InWindow || e.InBubble));

    public IReadOnlyList<TranslationEngineItem> GetWindowEngines() =>
        Engines.Where(e => IsEngineUsable(e) && e.InWindow).ToList();

    public IReadOnlyList<TranslationEngineItem> GetBubbleEngines() =>
        Engines.Where(e => IsEngineUsable(e) && e.InBubble).ToList();

    public IReadOnlyList<TranslationEngineItem> GetBubbleOnDemandEngines() =>
        Engines.Where(e => IsEngineUsable(e) && !e.InBubble).ToList();

    public (string DisplayName, string ModelLabel, string AccentHex) ResolveEngineDisplay(TranslationEngineItem eng, IHostServices? host)
    {
        if (eng.Kind == TranslationProviderKind.Bilibili)
            return (Loc.L(host, "哔哩哔哩 Index-Translate", "Bilibili Index-Translate"), BilibiliModel, "#FB7299");
        if (eng.Kind == TranslationProviderKind.MicrosoftEdge)
            return (Loc.L(host, "微软 Edge 翻译", "Microsoft Edge"), "Edge", "#0078D4");

        AiProviderAccount? acc = AiProvidersList.FirstOrDefault(p => string.Equals(p.Uid, eng.ProviderUid, StringComparison.OrdinalIgnoreCase));
        if (acc != null)
            return (string.IsNullOrWhiteSpace(acc.DisplayName) ? Loc.L(host, "自定义提供商", "Custom Provider") : acc.DisplayName, eng.Model, acc.AccentHex);

        return (Loc.L(host, "自定义 AI", "Custom AI"), eng.Model, "#0067C0");
    }

    public string ResolveEnginePresetId(TranslationEngineItem eng)
    {
        if (eng.Kind != TranslationProviderKind.CustomAi) return "";
        AiProviderAccount? acc = AiProvidersList.FirstOrDefault(p => string.Equals(p.Uid, eng.ProviderUid, StringComparison.OrdinalIgnoreCase));
        return acc?.PresetId ?? "";
    }

    public TranslationTargetSpec? ToTargetSpec(TranslationEngineItem eng, IHostServices? host)
    {
        if (!IsEngineUsable(eng)) return null;
        (string name, string modelLabel, string accent) = ResolveEngineDisplay(eng, host);
        if (eng.Kind == TranslationProviderKind.Bilibili)
        {
            return new TranslationTargetSpec
            {
                EngineId = eng.Id,
                Kind = TranslationProviderKind.Bilibili,
                DisplayName = name,
                ModelName = BilibiliModel,
                AccentHex = accent
            };
        }
        if (eng.Kind == TranslationProviderKind.MicrosoftEdge)
        {
            return new TranslationTargetSpec
            {
                EngineId = eng.Id,
                Kind = TranslationProviderKind.MicrosoftEdge,
                DisplayName = name,
                ModelName = modelLabel,
                AccentHex = accent
            };
        }

        AiProviderAccount? acc = AiProvidersList.FirstOrDefault(p => string.Equals(p.Uid, eng.ProviderUid, StringComparison.OrdinalIgnoreCase));
        if (acc == null) return null;

        return new TranslationTargetSpec
        {
            EngineId = eng.Id,
            Kind = TranslationProviderKind.CustomAi,
            DisplayName = name,
            ModelName = eng.Model,
            AccentHex = accent,
            ProviderPresetId = acc.PresetId,
            BaseUrl = acc.BaseUrl,
            ApiKey = acc.GetDecryptedApiKey(),
            SystemPrompt = AiSystemPrompt
        };
    }

    public TranslationRequest BuildWindowRequest(IHostServices? host, string text, string sourceLang, string targetLang, bool autoOnly = true)
    {
        var req = new TranslationRequest
        {
            Text = text,
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            BilibiliModel = BilibiliModel,
            UseBilibili = UseBilibili,
            UseMicrosoftEdge = UseMicrosoftEdge,
            UseCustomAi = UseCustomAi,
            CustomAiSystemPrompt = AiSystemPrompt
        };
        foreach (TranslationEngineItem eng in GetWindowEngines())
        {
            if (autoOnly && string.Equals(eng.Trigger, "ondemand", StringComparison.OrdinalIgnoreCase))
                continue;
            TranslationTargetSpec? spec = ToTargetSpec(eng, host);
            if (spec != null) req.Targets.Add(spec);
        }
        return req;
    }

    public TranslationRequest BuildBubbleRequest(IHostServices? host, string text)
    {
        var req = new TranslationRequest
        {
            Text = text,
            SourceLanguage = Languages.AutoCode,
            TargetLanguage = Languages.AutoCode,
            BilibiliModel = BilibiliModel,
            UseBilibili = UseBilibili,
            UseMicrosoftEdge = UseMicrosoftEdge,
            UseCustomAi = UseCustomAi,
            CustomAiSystemPrompt = AiSystemPrompt
        };
        var bubbleEngines = GetBubbleEngines();
        foreach (TranslationEngineItem eng in bubbleEngines)
        {
            if (string.Equals(eng.Trigger, "ondemand", StringComparison.OrdinalIgnoreCase))
                continue;
            TranslationTargetSpec? spec = ToTargetSpec(eng, host);
            if (spec != null) req.Targets.Add(spec);
        }
        if (req.Targets.Count == 0 && bubbleEngines.Count > 0)
        {
            TranslationTargetSpec? firstSpec = ToTargetSpec(bubbleEngines[0], host);
            if (firstSpec != null) req.Targets.Add(firstSpec);
        }
        return req;
    }

    public TranslationRequest BuildSingleEngineRequest(IHostServices? host, string engineId, string text, string sourceLang, string targetLang)
    {
        var req = new TranslationRequest
        {
            Text = text,
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            BilibiliModel = BilibiliModel,
            CustomAiSystemPrompt = AiSystemPrompt
        };
        TranslationEngineItem? eng = Engines.FirstOrDefault(e => string.Equals(e.Id, engineId, StringComparison.OrdinalIgnoreCase));
        if (eng != null)
        {
            TranslationTargetSpec? spec = ToTargetSpec(eng, host);
            if (spec != null) req.Targets.Add(spec);
        }
        return req;
    }
}

/// <summary>单个 AI 服务商凭据配置（预设单例，自定义 OpenAI 兼容支持多命名实例）。</summary>
public sealed class AiProviderAccount
{
    public string Uid { get; set; } = "";
    public string PresetId { get; set; } = AiProviders.DefaultProviderId;
    public string DisplayName { get; set; } = "DeepSeek";
    public string AccentHex { get; set; } = "#2563EB";
    public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
    public string ApiKeyProtected { get; set; } = "";
    public List<string> CachedModels { get; set; } = new();

    public bool IsCustom => string.Equals(PresetId, AiProviders.CustomId, StringComparison.OrdinalIgnoreCase);

    public string GetDecryptedApiKey() => AiSecretStore.Unprotect(ApiKeyProtected);

    public void SetApiKey(string? plain) => ApiKeyProtected = AiSecretStore.Protect(plain);
}

/// <summary>统一翻译引擎队列中的一项（内置引擎或某个服务商下的具体 AI 模型）。</summary>
public sealed class TranslationEngineItem
{
    public string Id { get; set; } = "";
    public TranslationProviderKind Kind { get; set; } = TranslationProviderKind.Bilibili;
    public string ProviderUid { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>"auto"（自动并发翻译）或 "ondemand"（折叠，点开再译省 Token）。</summary>
    public string Trigger { get; set; } = "auto";
    public bool InWindow { get; set; } = true;
    public bool InBubble { get; set; } = true;
}

/// <summary>唯一的文案出口：中文在前、英文在后，读取时按宿主当前语言现算。</summary>
internal static class Loc
{
    public static bool IsEnglish(IHostServices? host) =>
        host?.Language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true;

    public static string L(IHostServices? host, string zh, string en) => IsEnglish(host) ? en : zh;
}
