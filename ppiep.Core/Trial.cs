using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ppiep.Core;

public enum TrialState { Active, Expired, Tampered }

public sealed record TrialResult(TrialState State, DateTimeOffset StartedUtc, DateTimeOffset ExpiresUtc, int DaysLeft);

public sealed class TrialManager
{
    public const int TrialDays = 30;
    private const string Format = "ppiep.trial.v1";
    private static readonly TimeSpan RollbackTolerance = TimeSpan.FromMinutes(5);

    private static readonly byte[] HmacKeyA = { 0x50, 0x54, 0x52, 0x49, 0x41, 0x4C, 0x2D, 0x4B, 0x45, 0x59, 0x2D, 0x32, 0x30, 0x32, 0x36, 0x2D };
    private static readonly byte[] HmacKeyB = { 0x70, 0x70, 0x69, 0x65, 0x70, 0x2D, 0x74, 0x6F, 0x6F, 0x6C, 0x2D, 0x74, 0x72, 0x69, 0x61, 0x6C };

    private readonly string[] _paths;
    private readonly string _machineId;

    public TrialManager(IEnumerable<string> storePaths, string machineId)
    {
        _paths = storePaths?.ToArray() ?? throw new ArgumentNullException(nameof(storePaths));
        if (_paths.Length == 0) throw new ArgumentException("at least one store path required", nameof(storePaths));
        _machineId = machineId ?? throw new ArgumentNullException(nameof(machineId));
    }

        public TrialResult Evaluate(DateTimeOffset nowUtc)
    {
        var valid = new List<TrialRecord>();
        bool anyInvalid = false;
        foreach (string path in _paths)
        {
            if (!File.Exists(path)) continue;
            var rec = TryRead(path);
            if (rec == null) anyInvalid = true;
            else valid.Add(rec);
        }

        if (anyInvalid) return Tampered();

        if (valid.Count == 0)
        {
            var fresh = new TrialRecord(_machineId, nowUtc.ToUnixTimeSeconds(), nowUtc.ToUnixTimeSeconds());
            WriteAll(fresh);
            return Active(fresh, nowUtc);
        }

        var chosen = valid.OrderBy(r => r.Started).ThenBy(r => r.LastSeen).First();
        long lastSeen = valid.Max(r => r.LastSeen);

        if (nowUtc < DateTimeOffset.FromUnixTimeSeconds(lastSeen).Subtract(RollbackTolerance))
            return Tampered();

        var startedUtc = DateTimeOffset.FromUnixTimeSeconds(chosen.Started);
        var expiresUtc = startedUtc.AddDays(TrialDays);
        if (nowUtc >= expiresUtc)
        {
            if (nowUtc.ToUnixTimeSeconds() > lastSeen)
                WriteAll(new TrialRecord(_machineId, chosen.Started, nowUtc.ToUnixTimeSeconds()));
            return new TrialResult(TrialState.Expired, startedUtc, expiresUtc, 0);
        }

        if (nowUtc.ToUnixTimeSeconds() > lastSeen)
            WriteAll(new TrialRecord(_machineId, chosen.Started, nowUtc.ToUnixTimeSeconds()));
        return Active(chosen, nowUtc);
    }

    private static TrialResult Active(TrialRecord rec, DateTimeOffset nowUtc)
    {
        var startedUtc = DateTimeOffset.FromUnixTimeSeconds(rec.Started);
        var expiresUtc = startedUtc.AddDays(TrialDays);
        int daysLeft = (int)Math.Ceiling((expiresUtc - nowUtc).TotalDays);
        return new TrialResult(TrialState.Active, startedUtc, expiresUtc, daysLeft);
    }

    private static TrialResult Tampered()
        => new TrialResult(TrialState.Tampered, DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0);

    private sealed record TrialRecord(string Machine, long Started, long LastSeen);

        private static readonly string[] AcceptedFormats = { Format, "ppieptool.trial.v1" };

    private TrialRecord? TryRead(string path)
    {
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path));
            if (node == null) return null;
            string? format = node["format"]?.GetValue<string>();
            string? machine = node["machine"]?.GetValue<string>();
            long started = node["started"]?.GetValue<long>() ?? -1;
            long lastSeen = node["last_seen"]?.GetValue<long>() ?? -1;
            string? hmac = node["hmac"]?.GetValue<string>();
            if (format == null || machine == null || hmac == null) return null;
            if (!AcceptedFormats.Contains(format, StringComparer.Ordinal)) return null;
            if (started <= 0 || lastSeen < started) return null;
            if (!string.Equals(machine, _machineId, StringComparison.Ordinal)) return null;
            if (!string.Equals(hmac, ComputeHmac(format, machine, started, lastSeen), StringComparison.Ordinal)) return null;
            return new TrialRecord(machine, started, lastSeen);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void WriteAll(TrialRecord rec)
    {
        string json = Serialize(rec);
        foreach (string path in _paths)
        {
            try
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, json);
            }
            catch (IOException) {  }
            catch (UnauthorizedAccessException) {  }
        }
    }

    private static string Serialize(TrialRecord rec)
    {
        var obj = new JsonObject
        {
            ["format"] = Format,
            ["machine"] = rec.Machine,
            ["started"] = rec.Started,
            ["last_seen"] = rec.LastSeen,
            ["hmac"] = ComputeHmac(Format, rec.Machine, rec.Started, rec.LastSeen),
        };
        return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ComputeHmac(string format, string machine, long started, long lastSeen)
    {
        byte[] key = HmacKeyA.Concat(HmacKeyB).ToArray();
        using var h = new HMACSHA256(key);
        byte[] mac = h.ComputeHash(Encoding.UTF8.GetBytes($"{format}|{machine}|{started}|{lastSeen}"));
        var sb = new StringBuilder(mac.Length * 2);
        foreach (byte b in mac) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}
