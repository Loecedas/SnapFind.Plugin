using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnapFind.Plugin.SnapStudio;

public sealed class CaptureHistoryEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTime CapturedAt { get; init; } = DateTime.Now;
    public string ActionLabel { get; init; } = "截图快照";
    public ScreenSnapshot Snapshot { get; init; } = null!;
    public BitmapSource? CompositedBitmap { get; init; }
    public Rect SelectionPixelRect { get; init; }
    public List<AnnotationItem> Annotations { get; init; } = new();
    public int StepCounter { get; init; } = 1;

    public string DisplayTitle =>
        $"{ActionLabel} · {(int)Math.Round(SelectionPixelRect.Width)}×{(int)Math.Round(SelectionPixelRect.Height)}";

    public string DisplaySubtitle =>
        $"{CapturedAt:HH:mm:ss} · " + SnapStudioPlugin.L($"{Annotations.Count} 处矢量标注", $"{Annotations.Count} annotation(s)");
}

public static class CaptureHistoryStore
{
    public const int MaxEntries = 8;

    private static readonly object SyncRoot = new();
    private static readonly List<CaptureHistoryEntry> Entries = new();
    private static bool _loaded;

    private static string HistoryDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SnapFind",
        "SnapFind.Plugin.SnapStudio",
        "history");

    public static int Count
    {
        get
        {
            EnsureLoaded();
            lock (SyncRoot) return Entries.Count;
        }
    }

    public static CaptureHistoryEntry? GetLatest()
    {
        EnsureLoaded();
        lock (SyncRoot)
        {
            return Entries.Count > 0 ? Entries[0] : null;
        }
    }

    public static IReadOnlyList<CaptureHistoryEntry> GetEntries()
    {
        EnsureLoaded();
        lock (SyncRoot)
        {
            return Entries.ToList();
        }
    }

    public static void Push(
        string actionLabel,
        ScreenSnapshot snapshot,
        BitmapSource? compositedBitmap,
        Rect selectionPixelRect,
        IReadOnlyList<AnnotationItem> annotations,
        int stepCounter)
    {
        if (snapshot == null || selectionPixelRect.IsEmpty || selectionPixelRect.Width < 8 || selectionPixelRect.Height < 8)
            return;

        EnsureLoaded();

        var clonedAnnos = new List<AnnotationItem>(annotations.Count);
        for (int i = 0; i < annotations.Count; i++)
        {
            clonedAnnos.Add(CloneAnnotation(annotations[i]));
        }

        var entry = new CaptureHistoryEntry
        {
            CapturedAt = DateTime.Now,
            ActionLabel = string.IsNullOrWhiteSpace(actionLabel) ? SnapStudioPlugin.L("截图快照", "Snapshot") : actionLabel,
            Snapshot = snapshot,
            CompositedBitmap = compositedBitmap,
            SelectionPixelRect = selectionPixelRect,
            Annotations = clonedAnnos,
            StepCounter = Math.Max(1, stepCounter)
        };

        List<Guid> keepIds;
        lock (SyncRoot)
        {
            if (Entries.Count > 0 && IsDuplicateOf(Entries[0], entry))
            {
                Entries[0] = entry;
            }
            else
            {
                Entries.Insert(0, entry);
                if (Entries.Count > MaxEntries)
                {
                    Entries.RemoveRange(MaxEntries, Entries.Count - MaxEntries);
                }
            }
            keepIds = Entries.Select(e => e.Id).ToList();
        }

        _ = Task.Run(() => PersistEntryAndPrune(entry, keepIds));
    }

    public static void Clear()
    {
        lock (SyncRoot)
        {
            Entries.Clear();
            _loaded = true;
        }
        try
        {
            if (Directory.Exists(HistoryDir))
            {
                Directory.Delete(HistoryDir, recursive: true);
            }
        }
        catch { }
    }

    public static AnnotationItem CloneAnnotation(AnnotationItem src)
    {
        return new AnnotationItem
        {
            Tool = src.Tool,
            StrokeColor = src.StrokeColor,
            StrokeThickness = src.StrokeThickness,
            IsFilled = src.IsFilled,
            DrawLightBorder = src.DrawLightBorder,
            StartPoint = src.StartPoint,
            EndPoint = src.EndPoint,
            Points = src.Points != null ? new List<Point>(src.Points) : new List<Point>(),
            Text = src.Text,
            FontSize = src.FontSize,
            TextBoxWidth = src.TextBoxWidth,
            TextHasBackground = src.TextHasBackground,
            StepIndex = src.StepIndex,
            RedactionStrength = src.RedactionStrength,
            IsRegionRedaction = src.IsRegionRedaction,
            DetectedLabel = src.DetectedLabel
        };
    }

    private static void EnsureLoaded()
    {
        lock (SyncRoot)
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                if (!Directory.Exists(HistoryDir)) return;
                var jsonFiles = Directory.GetFiles(HistoryDir, "*.json");
                var loaded = new List<CaptureHistoryEntry>();

                foreach (var file in jsonFiles)
                {
                    try
                    {
                        var dto = JsonSerializer.Deserialize<PersistedEntryDto>(File.ReadAllText(file));
                        if (dto == null) continue;

                        string snapPath = Path.Combine(HistoryDir, $"{dto.Id}.snap.png");
                        if (!File.Exists(snapPath)) continue;

                        var snapBmp = LoadBitmapFromFile(snapPath);
                        if (snapBmp == null) continue;

                        int stride = snapBmp.PixelWidth * 4;
                        byte[] pixels = new byte[stride * snapBmp.PixelHeight];
                        snapBmp.CopyPixels(pixels, stride, 0);

                        var snapshot = new ScreenSnapshot
                        {
                            Bitmap = snapBmp,
                            Pixels = pixels,
                            Stride = stride,
                            VirtualLeft = dto.VirtualLeft,
                            VirtualTop = dto.VirtualTop,
                            PixelWidth = snapBmp.PixelWidth,
                            PixelHeight = snapBmp.PixelHeight
                        };

                        string compPath = Path.Combine(HistoryDir, $"{dto.Id}.comp.png");
                        BitmapSource? compBmp = File.Exists(compPath) ? LoadBitmapFromFile(compPath) : null;

                        loaded.Add(new CaptureHistoryEntry
                        {
                            Id = dto.Id,
                            CapturedAt = dto.CapturedAt,
                            ActionLabel = dto.ActionLabel ?? "截图快照",
                            Snapshot = snapshot,
                            CompositedBitmap = compBmp,
                            SelectionPixelRect = new Rect(dto.SelX, dto.SelY, dto.SelW, dto.SelH),
                            StepCounter = Math.Max(1, dto.StepCounter),
                            Annotations = dto.Annotations.Select(a => new AnnotationItem
                            {
                                Tool = (AnnotationTool)a.Tool,
                                StrokeColor = Color.FromArgb(a.A, a.R, a.G, a.B),
                                StrokeThickness = a.StrokeThickness,
                                IsFilled = a.IsFilled,
                                DrawLightBorder = a.DrawLightBorder,
                                StartPoint = new Point(a.StartX, a.StartY),
                                EndPoint = new Point(a.EndX, a.EndY),
                                Points = a.Points.Select(p => new Point(p.X, p.Y)).ToList(),
                                Text = a.Text ?? string.Empty,
                                FontSize = a.FontSize,
                                TextBoxWidth = a.TextBoxWidth,
                                TextHasBackground = a.TextHasBackground,
                                StepIndex = a.StepIndex,
                                RedactionStrength = a.RedactionStrength,
                                IsRegionRedaction = a.IsRegionRedaction,
                                DetectedLabel = a.DetectedLabel
                            }).ToList()
                        });
                    }
                    catch { }
                }

                Entries.AddRange(loaded.OrderByDescending(e => e.CapturedAt).Take(MaxEntries));
            }
            catch { }
        }
    }

    private static void PersistEntryAndPrune(CaptureHistoryEntry entry, List<Guid> keepIds)
    {
        try
        {
            Directory.CreateDirectory(HistoryDir);
            SaveBitmapToFile(entry.Snapshot.Bitmap, Path.Combine(HistoryDir, $"{entry.Id}.snap.png"));
            if (entry.CompositedBitmap != null)
            {
                SaveBitmapToFile(entry.CompositedBitmap, Path.Combine(HistoryDir, $"{entry.Id}.comp.png"));
            }

            var dto = new PersistedEntryDto
            {
                Id = entry.Id,
                CapturedAt = entry.CapturedAt,
                ActionLabel = entry.ActionLabel,
                VirtualLeft = entry.Snapshot.VirtualLeft,
                VirtualTop = entry.Snapshot.VirtualTop,
                SelX = entry.SelectionPixelRect.X,
                SelY = entry.SelectionPixelRect.Y,
                SelW = entry.SelectionPixelRect.Width,
                SelH = entry.SelectionPixelRect.Height,
                StepCounter = entry.StepCounter,
                Annotations = entry.Annotations.Select(a => new PersistedAnnotationDto
                {
                    Tool = (int)a.Tool,
                    A = a.StrokeColor.A,
                    R = a.StrokeColor.R,
                    G = a.StrokeColor.G,
                    B = a.StrokeColor.B,
                    StrokeThickness = a.StrokeThickness,
                    IsFilled = a.IsFilled,
                    DrawLightBorder = a.DrawLightBorder,
                    StartX = a.StartPoint.X,
                    StartY = a.StartPoint.Y,
                    EndX = a.EndPoint.X,
                    EndY = a.EndPoint.Y,
                    Points = a.Points.Select(p => new PointDto { X = p.X, Y = p.Y }).ToList(),
                    Text = a.Text,
                    FontSize = a.FontSize,
                    TextBoxWidth = a.TextBoxWidth,
                    TextHasBackground = a.TextHasBackground,
                    StepIndex = a.StepIndex,
                    RedactionStrength = a.RedactionStrength,
                    IsRegionRedaction = a.IsRegionRedaction,
                    DetectedLabel = a.DetectedLabel
                }).ToList()
            };

            File.WriteAllText(Path.Combine(HistoryDir, $"{entry.Id}.json"), JsonSerializer.Serialize(dto));

            var keepSet = keepIds.Select(id => id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.GetFiles(HistoryDir))
            {
                string name = Path.GetFileName(f);
                int dotIdx = name.IndexOf('.');
                string prefix = dotIdx > 0 ? name.Substring(0, dotIdx) : name;
                if (!keepSet.Contains(prefix))
                {
                    try { File.Delete(f); } catch { }
                }
            }
        }
        catch { }
    }

    private static BitmapSource? LoadBitmapFromFile(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            if (bmp.Format != PixelFormats.Bgra32)
            {
                var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
                conv.Freeze();
                return conv;
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveBitmapToFile(BitmapSource bmp, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
    }

    private static bool IsDuplicateOf(CaptureHistoryEntry a, CaptureHistoryEntry b)
    {
        if (!ReferenceEquals(a.Snapshot, b.Snapshot)) return false;
        if (Math.Abs(a.SelectionPixelRect.X - b.SelectionPixelRect.X) > 1.0 ||
            Math.Abs(a.SelectionPixelRect.Y - b.SelectionPixelRect.Y) > 1.0 ||
            Math.Abs(a.SelectionPixelRect.Width - b.SelectionPixelRect.Width) > 1.0 ||
            Math.Abs(a.SelectionPixelRect.Height - b.SelectionPixelRect.Height) > 1.0)
            return false;
        return a.Annotations.Count == b.Annotations.Count;
    }

    private sealed class PersistedEntryDto
    {
        public Guid Id { get; set; }
        public DateTime CapturedAt { get; set; }
        public string? ActionLabel { get; set; }
        public int VirtualLeft { get; set; }
        public int VirtualTop { get; set; }
        public double SelX { get; set; }
        public double SelY { get; set; }
        public double SelW { get; set; }
        public double SelH { get; set; }
        public int StepCounter { get; set; }
        public List<PersistedAnnotationDto> Annotations { get; set; } = new();
    }

    private sealed class PersistedAnnotationDto
    {
        public int Tool { get; set; }
        public byte A { get; set; }
        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }
        public double StrokeThickness { get; set; }
        public bool IsFilled { get; set; }
        public bool DrawLightBorder { get; set; }
        public double StartX { get; set; }
        public double StartY { get; set; }
        public double EndX { get; set; }
        public double EndY { get; set; }
        public List<PointDto> Points { get; set; } = new();
        public string? Text { get; set; }
        public double FontSize { get; set; }
        public double TextBoxWidth { get; set; }
        public bool TextHasBackground { get; set; }
        public int StepIndex { get; set; }
        public int RedactionStrength { get; set; }
        public bool IsRegionRedaction { get; set; }
        public string? DetectedLabel { get; set; }
    }

    private sealed class PointDto
    {
        public double X { get; set; }
        public double Y { get; set; }
    }
}
