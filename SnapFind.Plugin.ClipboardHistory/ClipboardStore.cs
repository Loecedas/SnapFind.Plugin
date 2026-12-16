using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SnapFind.Plugin.ClipboardHistory;

public sealed class ClipboardStore
{
    private readonly string _dataDir;
    private readonly string _imagesDir;
    private readonly string _indexPath;
    private readonly object _sync = new();
    private readonly List<ClipboardEntry> _entries = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public event Action? Changed;
    public event Action<string>? OcrUpdated;

    public ClipboardStore(string dataDirectory)
    {
        _dataDir = dataDirectory;
        _imagesDir = Path.Combine(_dataDir, "images");
        _indexPath = Path.Combine(_dataDir, "history.json");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_imagesDir);
        Load();
    }

    public string GetImagePath(string imageFileName) => Path.Combine(_imagesDir, imageFileName);

    public IReadOnlyList<ClipboardEntry> GetAll()
    {
        lock (_sync)
        {
            return _entries
                .OrderByDescending(e => e.IsPinned)
                .ThenByDescending(e => e.CreatedUtc)
                .ToList();
        }
    }

    public IReadOnlyList<string> GetDistinctApps()
    {
        lock (_sync)
        {
            return _entries
                .Select(e => e.SourceApp)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public int TotalCount { get { lock (_sync) { return _entries.Count; } } }

    public IReadOnlyList<(string App, int Count)> GetAppCounts()
    {
        lock (_sync)
        {
            return _entries
                .Where(e => !string.IsNullOrWhiteSpace(e.SourceApp))
                .GroupBy(e => e.SourceApp, StringComparer.OrdinalIgnoreCase)
                .Select(g => (App: g.First().SourceApp, Count: g.Count()))
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.App, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public ClipboardEntry? GetById(string id)
    {
        lock (_sync)
        {
            return _entries.FirstOrDefault(e => e.Id == id);
        }
    }

    public ClipboardEntry AddOrPromote(ClipboardEntry incoming, byte[]? pngBytes, int maxItems)
    {
        bool changed = false;
        ClipboardEntry result;

        lock (_sync)
        {
            ClipboardEntry? existing = !string.IsNullOrEmpty(incoming.ContentHash)
                ? _entries.FirstOrDefault(e => e.Type == incoming.Type && e.ContentHash == incoming.ContentHash)
                : null;

            if (existing != null)
            {
                existing.CreatedUtc = incoming.CreatedUtc;
                if (!string.IsNullOrWhiteSpace(incoming.SourceApp)) existing.SourceApp = incoming.SourceApp;
                if (!string.IsNullOrWhiteSpace(incoming.SourceProcess)) existing.SourceProcess = incoming.SourceProcess;
                result = existing;
                changed = true;
            }
            else
            {
                if (pngBytes is { Length: > 0 })
                {
                    string fileName = $"{incoming.Id}.png";
                    File.WriteAllBytes(GetImagePath(fileName), pngBytes);
                    incoming.ImageFileName = fileName;
                    incoming.ImageSizeBytes = pngBytes.Length;
                }

                _entries.Add(incoming);
                TrimExcessLocked(maxItems);
                result = incoming;
                changed = true;
            }

            if (changed) SaveLocked();
        }

        if (changed) Changed?.Invoke();
        return result;
    }

    public bool UpdateOcrResult(string id, string ocrText, ClipboardOcrStatus status)
    {
        bool updated = false;
        lock (_sync)
        {
            ClipboardEntry? item = _entries.FirstOrDefault(e => e.Id == id);
            if (item != null)
            {
                item.OcrText = ocrText ?? "";
                item.OcrStatus = status;
                SaveLocked();
                updated = true;
            }
        }
        if (updated) OcrUpdated?.Invoke(id);
        return updated;
    }

    public bool TogglePin(string id)
    {
        bool pinned = false;
        bool found = false;
        lock (_sync)
        {
            ClipboardEntry? item = _entries.FirstOrDefault(e => e.Id == id);
            if (item != null)
            {
                item.IsPinned = !item.IsPinned;
                pinned = item.IsPinned;
                found = true;
                SaveLocked();
            }
        }
        if (found) Changed?.Invoke();
        return pinned;
    }

    public bool Delete(string id)
    {
        bool removed = false;
        lock (_sync)
        {
            int idx = _entries.FindIndex(e => e.Id == id);
            if (idx >= 0)
            {
                ClipboardEntry target = _entries[idx];
                _entries.RemoveAt(idx);
                DeleteImageFileQuietly(target.ImageFileName);
                SaveLocked();
                removed = true;
            }
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    public int CleanupExpired(int retentionDays, int maxItems, DateTime? utcNowOverride = null)
    {
        DateTime now = utcNowOverride ?? DateTime.UtcNow;
        int removedCount = 0;

        lock (_sync)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].IsExpired(retentionDays, now))
                {
                    DeleteImageFileQuietly(_entries[i].ImageFileName);
                    _entries.RemoveAt(i);
                    removedCount++;
                }
            }

            removedCount += TrimExcessLocked(maxItems);
            PruneOrphanImagesLocked();

            if (removedCount > 0) SaveLocked();
        }

        if (removedCount > 0) Changed?.Invoke();
        return removedCount;
    }

    public int ClearUnpinned()
    {
        int removedCount = 0;
        lock (_sync)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (!_entries[i].IsPinned)
                {
                    DeleteImageFileQuietly(_entries[i].ImageFileName);
                    _entries.RemoveAt(i);
                    removedCount++;
                }
            }

            PruneOrphanImagesLocked();
            if (removedCount > 0) SaveLocked();
        }

        if (removedCount > 0) Changed?.Invoke();
        return removedCount;
    }

    public IReadOnlyList<ClipboardEntry> Search(
        string? query,
        ClipboardItemType? typeFilter,
        bool pinnedOnly,
        string? sourceApp,
        DateRangeFilter dateRange,
        DateTime? localNowOverride = null,
        string? semanticTab = null)
    {
        string q = (query ?? "").Trim();
        DateTime localNow = localNowOverride ?? DateTime.Now;
        DateTime startOfToday = localNow.Date;

        lock (_sync)
        {
            IEnumerable<ClipboardEntry> seq = _entries;

            if (pinnedOnly) seq = seq.Where(e => e.IsPinned);

            if (!string.IsNullOrEmpty(semanticTab))
            {
                seq = semanticTab switch
                {
                    "text" => seq.Where(e => e.Type is ClipboardItemType.Text or ClipboardItemType.RichText),
                    "image" => seq.Where(e => e.Type == ClipboardItemType.Image || e.IsSingleImageFile()),
                    "link" => seq.Where(e => e.IsHttpUrl(out _)),
                    "color" => seq.Where(e => e.IsColorHex(out _, out _)),
                    "files" => seq.Where(e => e.Type == ClipboardItemType.Files),
                    _ => seq
                };
            }
            else if (typeFilter.HasValue)
            {
                seq = typeFilter.Value == ClipboardItemType.Image
                    ? seq.Where(e => e.Type == ClipboardItemType.Image || e.IsSingleImageFile())
                    : seq.Where(e => e.Type == typeFilter.Value);
            }

            if (!string.IsNullOrWhiteSpace(sourceApp))
            {
                seq = seq.Where(e => string.Equals(e.SourceApp, sourceApp, StringComparison.OrdinalIgnoreCase));
            }

            if (dateRange != DateRangeFilter.All)
            {
                seq = seq.Where(e =>
                {
                    DateTime localTime = e.CreatedUtc.ToLocalTime();
                    return dateRange switch
                    {
                        DateRangeFilter.Today => localTime >= startOfToday,
                        DateRangeFilter.Yesterday => localTime >= startOfToday.AddDays(-1) && localTime < startOfToday,
                        DateRangeFilter.Last3Days => (localNow - localTime) <= TimeSpan.FromDays(3),
                        DateRangeFilter.Last7Days => (localNow - localTime) <= TimeSpan.FromDays(7),
                        _ => true
                    };
                });
            }

            if (q.Length > 0)
            {
                seq = seq.Where(e => MatchesQuery(e, q));
            }

            return seq
                .OrderByDescending(e => e.IsPinned)
                .ThenByDescending(e => e.CreatedUtc)
                .ToList();
        }
    }

    public static string ComputeHash(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash);
    }

    public static string ComputeHash(byte[] bytes)
    {
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    private static bool MatchesQuery(ClipboardEntry entry, string query)
    {
        if (entry.SourceApp.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (entry.PlainText.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (entry.OcrText.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (entry.FilePaths.Any(p => p.Contains(query, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    private int TrimExcessLocked(int maxItems)
    {
        if (maxItems <= 0) return 0;
        int removed = 0;

        while (_entries.Count > maxItems)
        {
            ClipboardEntry? oldestUnpinned = _entries
                .Where(e => !e.IsPinned)
                .OrderBy(e => e.CreatedUtc)
                .FirstOrDefault();

            if (oldestUnpinned == null) break;
            DeleteImageFileQuietly(oldestUnpinned.ImageFileName);
            _entries.Remove(oldestUnpinned);
            removed++;
        }

        return removed;
    }

    private void PruneOrphanImagesLocked()
    {
        try
        {
            if (!Directory.Exists(_imagesDir)) return;
            var active = new HashSet<string>(
                _entries.Where(e => !string.IsNullOrEmpty(e.ImageFileName)).Select(e => e.ImageFileName!),
                StringComparer.OrdinalIgnoreCase);

            foreach (string file in Directory.GetFiles(_imagesDir, "*.png"))
            {
                string name = Path.GetFileName(file);
                if (!active.Contains(name))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
    }

    private void DeleteImageFileQuietly(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return;
        try
        {
            string fullPath = GetImagePath(fileName);
            if (File.Exists(fullPath)) File.Delete(fullPath);
        }
        catch { }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_indexPath)) return;
            string json = File.ReadAllText(_indexPath, Encoding.UTF8);
            List<ClipboardEntry>? loaded = JsonSerializer.Deserialize<List<ClipboardEntry>>(json, JsonOptions);
            if (loaded != null)
            {
                _entries.Clear();
                _entries.AddRange(loaded);
            }
        }
        catch
        {
            _entries.Clear();
        }
    }

    private void SaveLocked()
    {
        try
        {
            string tempPath = _indexPath + ".tmp";
            string json = JsonSerializer.Serialize(_entries, JsonOptions);
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, _indexPath, overwrite: true);
        }
        catch { }
    }
}
