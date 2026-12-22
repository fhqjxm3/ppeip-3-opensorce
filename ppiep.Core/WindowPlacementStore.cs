using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public sealed record WindowPlacementRecord(
    string WindowKey,
    double Left,
    double Top,
    double Width,
    double Height,
    double NormX,
    double NormY,
    double NormW,
    double NormH,
    double ScreenWidth,
    double ScreenHeight,
    double DpiScale,
    bool IsPinned,
    DateTimeOffset UpdatedUtc)
{
    public bool HasValidBounds =>
        !double.IsNaN(Left) && !double.IsInfinity(Left)
        && !double.IsNaN(Top) && !double.IsInfinity(Top)
        && !double.IsNaN(Width) && !double.IsInfinity(Width) && Width >= 200.0
        && !double.IsNaN(Height) && !double.IsInfinity(Height) && Height >= 160.0;
}

public sealed record WindowLayoutTelemetryEvent(
    string EventId,
    int SchemaVersion,
    string WindowKey,
    double NormX,
    double NormY,
    double NormW,
    double NormH,
    double ScreenWidth,
    double ScreenHeight,
    double DpiScale,
    string MonitorRole,
    bool IsPinned,
    string Trigger,
    string ClientAnonymousId,
    string AppVersion,
    DateTimeOffset TimestampUtc);

public sealed record WindowOptimalDefault(
    string WindowKey,
    int SampleCount,
    double MedianNormX,
    double MedianNormY,
    double MedianNormW,
    double MedianNormH,
    double TrimmedMeanNormX,
    double TrimmedMeanNormY,
    double TrimmedMeanNormW,
    double TrimmedMeanNormH);

public interface IWindowLayoutTelemetrySink
{
    bool IsRemoteUploadEnabled { get; }
    int PendingCount { get; }
    void Enqueue(WindowLayoutTelemetryEvent layoutEvent);
    IReadOnlyList<WindowLayoutTelemetryEvent> DrainPending(int maxBatch = 100);
}

public sealed class LocalJsonlWindowLayoutSink : IWindowLayoutTelemetrySink
{
    private readonly Func<string> _queuePathResolver;
    private readonly object _sync = new();

    public LocalJsonlWindowLayoutSink(Func<string> queuePathResolver)
    {
        _queuePathResolver = queuePathResolver ?? throw new ArgumentNullException(nameof(queuePathResolver));
    }

    public bool IsRemoteUploadEnabled => false;

    public int PendingCount
    {
        get
        {
            lock (_sync)
            {
                try
                {
                    string path = _queuePathResolver();
                    if (!File.Exists(path)) return 0;
                    int count = 0;
                    foreach (string line in File.ReadLines(path, Encoding.UTF8))
                    {
                        if (!string.IsNullOrWhiteSpace(line)) count++;
                    }
                    return count;
                }
                catch
                {
                    return 0;
                }
            }
        }
    }

    public void Enqueue(WindowLayoutTelemetryEvent layoutEvent)
    {
        if (layoutEvent == null) return;
        lock (_sync)
        {
            try
            {
                string path = _queuePathResolver();
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir!);
                string json = JsonSerializer.Serialize(layoutEvent);
                File.AppendAllText(path, json + "\n", Encoding.UTF8);
            }
            catch
            {
            }
        }
    }

    public IReadOnlyList<WindowLayoutTelemetryEvent> DrainPending(int maxBatch = 100)
    {
        if (maxBatch <= 0) return Array.Empty<WindowLayoutTelemetryEvent>();
        lock (_sync)
        {
            try
            {
                string path = _queuePathResolver();
                if (!File.Exists(path)) return Array.Empty<WindowLayoutTelemetryEvent>();

                var allLines = File.ReadAllLines(path, Encoding.UTF8)
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .ToList();
                if (allLines.Count == 0) return Array.Empty<WindowLayoutTelemetryEvent>();

                var batch = new List<WindowLayoutTelemetryEvent>(Math.Min(maxBatch, allLines.Count));
                int consumed = 0;
                for (int i = 0; i < allLines.Count && batch.Count < maxBatch; i++)
                {
                    consumed = i + 1;
                    try
                    {
                        var ev = JsonSerializer.Deserialize<WindowLayoutTelemetryEvent>(allLines[i]);
                        if (ev != null) batch.Add(ev);
                    }
                    catch
                    {
                    }
                }

                var remaining = allLines.Skip(consumed).ToList();
                if (remaining.Count == 0)
                    File.WriteAllText(path, string.Empty, Encoding.UTF8);
                else
                    File.WriteAllLines(path, remaining, Encoding.UTF8);

                return batch;
            }
            catch
            {
                return Array.Empty<WindowLayoutTelemetryEvent>();
            }
        }
    }
}

public static class WindowPlacementStore
{
    public const int SchemaVersion = 1;

    private static readonly object Sync = new();
    private static readonly Dictionary<string, WindowPlacementRecord> Records = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;
    private static string _clientAnonymousId = string.Empty;

    private static readonly LocalJsonlWindowLayoutSink DefaultSink = new(ResolveTelemetryQueuePath);

        public static string? StorePath { get; set; }

        public static string? TelemetryQueuePath { get; set; }

        public static IWindowLayoutTelemetrySink? CustomSink { get; set; }

    public static IWindowLayoutTelemetrySink ActiveSink => CustomSink ?? DefaultSink;

    public static int PendingTelemetryCount => ActiveSink.PendingCount;

    public static WindowPlacementRecord? TryGet(string? windowKey)
    {
        if (string.IsNullOrWhiteSpace(windowKey)) return null;
        lock (Sync)
        {
            EnsureLoadedLocked();
            return Records.TryGetValue(windowKey!.Trim(), out var rec) ? rec : null;
        }
    }

    public static WindowPlacementRecord SavePlacement(
        string windowKey,
        double left,
        double top,
        double width,
        double height,
        double screenLeft,
        double screenTop,
        double screenWidth,
        double screenHeight,
        double dpiScale = 1.0,
        bool? isPinned = null)
    {
        if (string.IsNullOrWhiteSpace(windowKey))
            throw new ArgumentException("windowKey가 비어 있습니다.", nameof(windowKey));

        string key = windowKey.Trim();
        double safeSw = screenWidth > 1.0 ? screenWidth : 1920.0;
        double safeSh = screenHeight > 1.0 ? screenHeight : 1080.0;
        double safeDpi = dpiScale > 0.1 && !double.IsNaN(dpiScale) && !double.IsInfinity(dpiScale) ? dpiScale : 1.0;

        double normX = Math.Round((left - screenLeft) / safeSw, 4);
        double normY = Math.Round((top - screenTop) / safeSh, 4);
        double normW = Math.Round(width / safeSw, 4);
        double normH = Math.Round(height / safeSh, 4);

        lock (Sync)
        {
            EnsureLoadedLocked();
            bool pinned = isPinned ?? (Records.TryGetValue(key, out var prev) && prev.IsPinned);
            var rec = new WindowPlacementRecord(
                WindowKey: key,
                Left: Math.Round(left, 1),
                Top: Math.Round(top, 1),
                Width: Math.Round(width, 1),
                Height: Math.Round(height, 1),
                NormX: normX,
                NormY: normY,
                NormW: normW,
                NormH: normH,
                ScreenWidth: Math.Round(safeSw, 1),
                ScreenHeight: Math.Round(safeSh, 1),
                DpiScale: Math.Round(safeDpi, 3),
                IsPinned: pinned,
                UpdatedUtc: DateTimeOffset.UtcNow);
            Records[key] = rec;
            SaveLocked();
            return rec;
        }
    }

    public static void SetPinned(string windowKey, bool isPinned)
    {
        if (string.IsNullOrWhiteSpace(windowKey)) return;
        string key = windowKey.Trim();
        lock (Sync)
        {
            EnsureLoadedLocked();
            if (Records.TryGetValue(key, out var existing))
            {
                Records[key] = existing with { IsPinned = isPinned, UpdatedUtc = DateTimeOffset.UtcNow };
            }
            else
            {
                Records[key] = new WindowPlacementRecord(
                    WindowKey: key,
                    Left: double.NaN,
                    Top: double.NaN,
                    Width: 0.0,
                    Height: 0.0,
                    NormX: 0.0,
                    NormY: 0.0,
                    NormW: 0.0,
                    NormH: 0.0,
                    ScreenWidth: 0.0,
                    ScreenHeight: 0.0,
                    DpiScale: 1.0,
                    IsPinned: isPinned,
                    UpdatedUtc: DateTimeOffset.UtcNow);
            }
            SaveLocked();
        }
    }

    public static void RecordTelemetry(
        string windowKey,
        double left,
        double top,
        double width,
        double height,
        double screenLeft,
        double screenTop,
        double screenWidth,
        double screenHeight,
        double dpiScale = 1.0,
        bool isPinned = false,
        string trigger = "close",
        string monitorRole = "primary",
        string? appVersion = null)
    {
        if (string.IsNullOrWhiteSpace(windowKey)) return;
        if (double.IsNaN(left) || double.IsNaN(top) || double.IsNaN(width) || double.IsNaN(height)) return;
        if (width < 200.0 || height < 160.0) return;

        string clientId;
        lock (Sync)
        {
            EnsureLoadedLocked();
            clientId = _clientAnonymousId;
        }

        double safeSw = screenWidth > 1.0 ? screenWidth : 1920.0;
        double safeSh = screenHeight > 1.0 ? screenHeight : 1080.0;
        double safeDpi = dpiScale > 0.1 && !double.IsNaN(dpiScale) && !double.IsInfinity(dpiScale) ? dpiScale : 1.0;

        var ev = new WindowLayoutTelemetryEvent(
            EventId: Guid.NewGuid().ToString("N"),
            SchemaVersion: SchemaVersion,
            WindowKey: windowKey.Trim(),
            NormX: Math.Round((left - screenLeft) / safeSw, 4),
            NormY: Math.Round((top - screenTop) / safeSh, 4),
            NormW: Math.Round(width / safeSw, 4),
            NormH: Math.Round(height / safeSh, 4),
            ScreenWidth: Math.Round(safeSw, 1),
            ScreenHeight: Math.Round(safeSh, 1),
            DpiScale: Math.Round(safeDpi, 3),
            MonitorRole: string.IsNullOrWhiteSpace(monitorRole) ? "primary" : monitorRole.Trim(),
            IsPinned: isPinned,
            Trigger: string.IsNullOrWhiteSpace(trigger) ? "close" : trigger.Trim(),
            ClientAnonymousId: clientId,
            AppVersion: string.IsNullOrWhiteSpace(appVersion) ? ResolveAppVersion() : appVersion!.Trim(),
            TimestampUtc: DateTimeOffset.UtcNow);

        ActiveSink.Enqueue(ev);
    }

    public static IReadOnlyList<WindowLayoutTelemetryEvent> DrainTelemetryBatch(int maxBatch = 100) =>
        ActiveSink.DrainPending(maxBatch);

    public static IReadOnlyDictionary<string, WindowPlacementRecord> SnapshotAll()
    {
        lock (Sync)
        {
            EnsureLoadedLocked();
            return new Dictionary<string, WindowPlacementRecord>(Records, StringComparer.OrdinalIgnoreCase);
        }
    }

        public static void Reset()
    {
        lock (Sync)
        {
            Records.Clear();
            _loaded = false;
            _clientAnonymousId = string.Empty;
            StorePath = null;
            TelemetryQueuePath = null;
            CustomSink = null;
        }
    }

        public static (double Left, double Top, double Width, double Height) ClampToWorkArea(
        double left,
        double top,
        double width,
        double height,
        double workLeft,
        double workTop,
        double workW,
        double workH,
        double minWidth = 340.0,
        double minHeight = 240.0)
    {
        double safeWorkW = workW > 100.0 && !double.IsNaN(workW) && !double.IsInfinity(workW) ? workW : 1280.0;
        double safeWorkH = workH > 100.0 && !double.IsNaN(workH) && !double.IsInfinity(workH) ? workH : 720.0;
        double safeWorkL = !double.IsNaN(workLeft) && !double.IsInfinity(workLeft) ? workLeft : 0.0;
        double safeWorkT = !double.IsNaN(workTop) && !double.IsInfinity(workTop) ? workTop : 0.0;

        double effMinW = Math.Min(minWidth, safeWorkW);
        double effMinH = Math.Min(minHeight, safeWorkH);

        double w = double.IsNaN(width) || double.IsInfinity(width) ? effMinW : width;
        double h = double.IsNaN(height) || double.IsInfinity(height) ? effMinH : height;
        w = Math.Max(effMinW, Math.Min(w, safeWorkW));
        h = Math.Max(effMinH, Math.Min(h, safeWorkH));

        double minVisW = Math.Min(80.0, w);
        double minVisH = Math.Min(30.0, h);

        double l = double.IsNaN(left) || double.IsInfinity(left) ? safeWorkL + (safeWorkW - w) / 2.0 : left;
        double t = double.IsNaN(top) || double.IsInfinity(top) ? safeWorkT + (safeWorkH - h) / 2.0 : top;

        if (l + w < safeWorkL + minVisW)
            l = safeWorkL;
        else if (l > safeWorkL + safeWorkW - minVisW)
            l = Math.Max(safeWorkL, safeWorkL + safeWorkW - w);

        if (t < safeWorkT)
            t = safeWorkT;
        else if (t > safeWorkT + safeWorkH - minVisH)
            t = Math.Max(safeWorkT, safeWorkT + safeWorkH - h);

        return (Math.Round(l, 1), Math.Round(t, 1), Math.Round(w, 1), Math.Round(h, 1));
    }

        public static IReadOnlyList<WindowOptimalDefault> ComputeOptimalDefaults(
        IEnumerable<WindowLayoutTelemetryEvent> events,
        int minSamples = 3)
    {
        if (events == null) return Array.Empty<WindowOptimalDefault>();
        int threshold = Math.Max(1, minSamples);

        var groups = events
            .Where(e => e != null
                && !string.IsNullOrWhiteSpace(e.WindowKey)
                && IsFinite(e.NormX) && IsFinite(e.NormY)
                && IsFinite(e.NormW) && IsFinite(e.NormH)
                && e.NormW > 0.05 && e.NormW <= 1.5
                && e.NormH > 0.05 && e.NormH <= 1.5)
            .GroupBy(e => e.WindowKey.Trim(), StringComparer.OrdinalIgnoreCase);

        var results = new List<WindowOptimalDefault>();
        foreach (var g in groups)
        {
            var list = g.ToList();
            if (list.Count < threshold) continue;

            var xs = list.Select(e => e.NormX).ToArray();
            var ys = list.Select(e => e.NormY).ToArray();
            var ws = list.Select(e => e.NormW).ToArray();
            var hs = list.Select(e => e.NormH).ToArray();

            results.Add(new WindowOptimalDefault(
                WindowKey: g.Key,
                SampleCount: list.Count,
                MedianNormX: Math.Round(Median(xs), 4),
                MedianNormY: Math.Round(Median(ys), 4),
                MedianNormW: Math.Round(Median(ws), 4),
                MedianNormH: Math.Round(Median(hs), 4),
                TrimmedMeanNormX: Math.Round(TrimmedMean(xs, 0.10), 4),
                TrimmedMeanNormY: Math.Round(TrimmedMean(ys, 0.10), 4),
                TrimmedMeanNormW: Math.Round(TrimmedMean(ws, 0.10), 4),
                TrimmedMeanNormH: Math.Round(TrimmedMean(hs, 0.10), 4)));
        }

        return results.OrderBy(r => r.WindowKey, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static double Median(double[] values)
    {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int n = sorted.Length;
        if (n == 0) return 0.0;
        return (n & 1) == 1
            ? sorted[n / 2]
            : (sorted[n / 2 - 1] + sorted[n / 2]) * 0.5;
    }

    private static double TrimmedMean(double[] values, double trimRatio)
    {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int n = sorted.Length;
        if (n == 0) return 0.0;
        int trim = (int)Math.Floor(n * trimRatio);
        if (trim * 2 >= n) trim = 0;
        double sum = 0.0;
        int count = n - 2 * trim;
        for (int i = trim; i < n - trim; i++) sum += sorted[i];
        return sum / count;
    }

    private sealed class PlacementStoreDto
    {
        public int schemaVersion { get; set; } = SchemaVersion;
        public string? clientAnonymousId { get; set; }
        public Dictionary<string, WindowPlacementRecordDto>? placements { get; set; }
    }

    private sealed class WindowPlacementRecordDto
    {
        public string? windowKey { get; set; }
        public double? left { get; set; }
        public double? top { get; set; }
        public double width { get; set; }
        public double height { get; set; }
        public double normX { get; set; }
        public double normY { get; set; }
        public double normW { get; set; }
        public double normH { get; set; }
        public double screenWidth { get; set; }
        public double screenHeight { get; set; }
        public double dpiScale { get; set; } = 1.0;
        public bool isPinned { get; set; }
        public DateTimeOffset updatedUtc { get; set; }
    }

    private static string ResolveAppVersion()
    {
        try
        {
            return Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "3.0.0.0";
        }
        catch
        {
            return "3.0.0.0";
        }
    }

    private static string ResolveStorePath()
    {
        if (!string.IsNullOrWhiteSpace(StorePath)) return StorePath!;
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ppiep");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "window_placements.json");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "ppiep_window_placements.json");
        }
    }

    private static string ResolveTelemetryQueuePath()
    {
        if (!string.IsNullOrWhiteSpace(TelemetryQueuePath)) return TelemetryQueuePath!;
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ppiep");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "window_layout_telemetry.jsonl");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "ppiep_window_layout_telemetry.jsonl");
        }
    }

    private static void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            string path = ResolveStorePath();
            if (File.Exists(path))
            {
                string raw = File.ReadAllText(path, Encoding.UTF8);
                var dto = JsonSerializer.Deserialize<PlacementStoreDto>(raw);
                if (dto != null)
                {
                    if (!string.IsNullOrWhiteSpace(dto.clientAnonymousId))
                        _clientAnonymousId = dto.clientAnonymousId!;
                    if (dto.placements != null)
                    {
                        foreach (var kv in dto.placements)
                        {
                            if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                            string key = kv.Key.Trim();
                            var r = kv.Value;
                            Records[key] = new WindowPlacementRecord(
                                WindowKey: key,
                                Left: r.left ?? double.NaN,
                                Top: r.top ?? double.NaN,
                                Width: r.width,
                                Height: r.height,
                                NormX: r.normX,
                                NormY: r.normY,
                                NormW: r.normW,
                                NormH: r.normH,
                                ScreenWidth: r.screenWidth,
                                ScreenHeight: r.screenHeight,
                                DpiScale: r.dpiScale > 0.1 ? r.dpiScale : 1.0,
                                IsPinned: r.isPinned,
                                UpdatedUtc: r.updatedUtc);
                        }
                    }
                }
            }
        }
        catch
        {
        }

        if (string.IsNullOrWhiteSpace(_clientAnonymousId))
            _clientAnonymousId = Guid.NewGuid().ToString("N");
    }

    private static void SaveLocked()
    {
        try
        {
            string path = ResolveStorePath();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir!);

            var map = new Dictionary<string, WindowPlacementRecordDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in Records)
            {
                var r = kv.Value;
                map[kv.Key] = new WindowPlacementRecordDto
                {
                    windowKey = r.WindowKey,
                    left = IsFinite(r.Left) ? r.Left : null,
                    top = IsFinite(r.Top) ? r.Top : null,
                    width = IsFinite(r.Width) ? r.Width : 0.0,
                    height = IsFinite(r.Height) ? r.Height : 0.0,
                    normX = IsFinite(r.NormX) ? r.NormX : 0.0,
                    normY = IsFinite(r.NormY) ? r.NormY : 0.0,
                    normW = IsFinite(r.NormW) ? r.NormW : 0.0,
                    normH = IsFinite(r.NormH) ? r.NormH : 0.0,
                    screenWidth = IsFinite(r.ScreenWidth) ? r.ScreenWidth : 0.0,
                    screenHeight = IsFinite(r.ScreenHeight) ? r.ScreenHeight : 0.0,
                    dpiScale = IsFinite(r.DpiScale) ? r.DpiScale : 1.0,
                    isPinned = r.IsPinned,
                    updatedUtc = r.UpdatedUtc,
                };
            }

            var dto = new PlacementStoreDto
            {
                schemaVersion = SchemaVersion,
                clientAnonymousId = _clientAnonymousId,
                placements = map,
            };
            string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
        catch
        {
        }
    }
}
