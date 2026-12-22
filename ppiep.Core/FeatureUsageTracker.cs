using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public sealed record FeatureUsageEvent(
    string EventId,
    int SchemaVersion,
    string FeatureKey,
    string Command,
    string Source,
    string ClientAnonymousId,
    string AppVersion,
    DateTimeOffset TimestampUtc,
    long LocalCumulativeCount);

public interface IFeatureUsageTelemetrySink
{
    bool IsRemoteUploadEnabled { get; }
    int PendingCount { get; }
    void Enqueue(FeatureUsageEvent usageEvent);
    IReadOnlyList<FeatureUsageEvent> DrainPending(int maxBatch = 100);
}

public sealed class LocalJsonlTelemetrySink : IFeatureUsageTelemetrySink
{
    private readonly Func<string> _queuePathResolver;
    private readonly object _sync = new();

    public LocalJsonlTelemetrySink(Func<string> queuePathResolver)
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

    public void Enqueue(FeatureUsageEvent usageEvent)
    {
        if (usageEvent == null) return;
        lock (_sync)
        {
            try
            {
                string path = _queuePathResolver();
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir!);
                string json = JsonSerializer.Serialize(usageEvent);
                File.AppendAllText(path, json + "\n", Encoding.UTF8);
            }
            catch
            {
            }
        }
    }

    public IReadOnlyList<FeatureUsageEvent> DrainPending(int maxBatch = 100)
    {
        if (maxBatch <= 0) return Array.Empty<FeatureUsageEvent>();
        lock (_sync)
        {
            try
            {
                string path = _queuePathResolver();
                if (!File.Exists(path)) return Array.Empty<FeatureUsageEvent>();

                var allLines = File.ReadAllLines(path, Encoding.UTF8)
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .ToList();
                if (allLines.Count == 0) return Array.Empty<FeatureUsageEvent>();

                var batch = new List<FeatureUsageEvent>(Math.Min(maxBatch, allLines.Count));
                int consumed = 0;
                for (int i = 0; i < allLines.Count && batch.Count < maxBatch; i++)
                {
                    consumed = i + 1;
                    try
                    {
                        var ev = JsonSerializer.Deserialize<FeatureUsageEvent>(allLines[i]);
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
                return Array.Empty<FeatureUsageEvent>();
            }
        }
    }
}

public static class FeatureUsageTracker
{
    public const int SchemaVersion = 1;

    private static readonly object Sync = new();
    private static readonly Dictionary<string, long> Counts = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;
    private static string _clientAnonymousId = string.Empty;

    private static readonly LocalJsonlTelemetrySink DefaultSink = new(ResolveTelemetryQueuePath);

        public static string? StorePath { get; set; }

        public static string? TelemetryQueuePath { get; set; }

        public static IFeatureUsageTelemetrySink? CustomSink { get; set; }

    public static IFeatureUsageTelemetrySink ActiveSink => CustomSink ?? DefaultSink;

    public static int PendingTelemetryCount => ActiveSink.PendingCount;

    public static long RecordUse(string featureKey, string? command = null, string source = "gui", string? appVersion = null)
    {
        if (string.IsNullOrWhiteSpace(featureKey)) return 0;
        string normalizedKey = featureKey.Trim();
        long newCount;
        string clientId;

        lock (Sync)
        {
            EnsureLoadedLocked();
            Counts.TryGetValue(normalizedKey, out long cur);
            newCount = cur + 1;
            Counts[normalizedKey] = newCount;
            clientId = _clientAnonymousId;
            SaveLocked();
        }

        var ev = new FeatureUsageEvent(
            EventId: Guid.NewGuid().ToString("N"),
            SchemaVersion: SchemaVersion,
            FeatureKey: normalizedKey,
            Command: (command ?? string.Empty).Trim(),
            Source: string.IsNullOrWhiteSpace(source) ? "gui" : source.Trim(),
            ClientAnonymousId: clientId,
            AppVersion: string.IsNullOrWhiteSpace(appVersion) ? ResolveAppVersion() : appVersion!.Trim(),
            TimestampUtc: DateTimeOffset.UtcNow,
            LocalCumulativeCount: newCount);

        ActiveSink.Enqueue(ev);
        return newCount;
    }

    public static long GetCount(string? featureKey)
    {
        if (string.IsNullOrWhiteSpace(featureKey)) return 0;
        lock (Sync)
        {
            EnsureLoadedLocked();
            return Counts.TryGetValue(featureKey!.Trim(), out long v) ? v : 0;
        }
    }

    public static IReadOnlyDictionary<string, long> SnapshotCounts()
    {
        lock (Sync)
        {
            EnsureLoadedLocked();
            return new Dictionary<string, long>(Counts, StringComparer.OrdinalIgnoreCase);
        }
    }

    public static IReadOnlyList<FeatureUsageEvent> DrainTelemetryBatch(int maxBatch = 100) =>
        ActiveSink.DrainPending(maxBatch);

        public static void Reset()
    {
        lock (Sync)
        {
            Counts.Clear();
            _loaded = false;
            _clientAnonymousId = string.Empty;
            StorePath = null;
            TelemetryQueuePath = null;
            CustomSink = null;
        }
    }

    private sealed class UsageStoreDto
    {
        public int schemaVersion { get; set; } = SchemaVersion;
        public string? clientAnonymousId { get; set; }
        public Dictionary<string, long>? counts { get; set; }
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
            return Path.Combine(dir, "usage_counts.json");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "ppiep_usage_counts.json");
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
            return Path.Combine(dir, "telemetry_queue.jsonl");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "ppiep_telemetry_queue.jsonl");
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
                var dto = JsonSerializer.Deserialize<UsageStoreDto>(raw);
                if (dto != null)
                {
                    if (!string.IsNullOrWhiteSpace(dto.clientAnonymousId))
                        _clientAnonymousId = dto.clientAnonymousId!;
                    if (dto.counts != null)
                    {
                        foreach (var kv in dto.counts)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0)
                                Counts[kv.Key.Trim()] = kv.Value;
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
            var dto = new UsageStoreDto
            {
                schemaVersion = SchemaVersion,
                clientAnonymousId = _clientAnonymousId,
                counts = new Dictionary<string, long>(Counts, StringComparer.OrdinalIgnoreCase),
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
