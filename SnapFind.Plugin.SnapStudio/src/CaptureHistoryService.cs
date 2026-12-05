using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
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

    public static int Count
    {
        get
        {
            lock (SyncRoot) return Entries.Count;
        }
    }

    public static CaptureHistoryEntry? GetLatest()
    {
        lock (SyncRoot)
        {
            return Entries.Count > 0 ? Entries[0] : null;
        }
    }

    public static IReadOnlyList<CaptureHistoryEntry> GetEntries()
    {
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
        }
    }

    public static void Clear()
    {
        lock (SyncRoot) Entries.Clear();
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
            StepIndex = src.StepIndex,
            RedactionStrength = src.RedactionStrength,
            IsRegionRedaction = src.IsRegionRedaction,
            DetectedLabel = src.DetectedLabel
        };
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
}
