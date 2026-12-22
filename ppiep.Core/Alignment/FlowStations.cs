using System.Text.Json;

namespace ppiep.Core;

public sealed record StationProfileVisit(int Index, string NodeId, string Distance);

public sealed record StationProfile(string DistanceUnit, IReadOnlyList<StationProfileVisit> Visits);

public sealed record StationVisitLabel(int Index, string NodeId, string Distance, string? Label);

public sealed record StationBinding(string StationSha256, IReadOnlyList<StationVisitLabel> Visits);

public static class FlowStations
{
    private static readonly string[] TopFields =
        { "source_sha256", "steps", "distance_unit", "start_distance", "visits" };
    private static readonly string[] EntryFields = { "index", "node_id", "distance", "label" };
    private const string LabelError = "station label must be nonempty text within Excel cell limit";

    public static StationBinding Bind(
        byte[] raw,
        string sourceSha256,
        IReadOnlyList<(string Link, string Direction)> steps,
        StationProfile profile)
    {
        try
        {
            using var doc = JsonContracts.Parse(raw);
            var data = doc.RootElement;
            JsonContracts.Object(data, TopFields);

            var srcEl = data.GetProperty("source_sha256");
            if (srcEl.ValueKind != JsonValueKind.String || srcEl.GetString() != sourceSha256)
                throw new ArgumentException("station workbook hash mismatch");

            if (!StepsMatch(data.GetProperty("steps"), steps))
                throw new ArgumentException("station route mismatch");

            var unitEl = data.GetProperty("distance_unit");
            if (unitEl.ValueKind != JsonValueKind.String || unitEl.GetString() != profile.DistanceUnit)
                throw new ArgumentException("station distance unit mismatch");

            var stationStart = JsonContracts.NumberElement(data.GetProperty("start_distance"), "station start");
            var profileStart = JsonContracts.Number(profile.Visits[0].Distance, "profile start");
            if (!stationStart.ValueEquals(profileStart))
                throw new ArgumentException("station start mismatch");

            var visitsEl = data.GetProperty("visits");
            if (visitsEl.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("station visits must be an array");

            var mapped = new Dictionary<int, string>();
            var seen = new HashSet<int>();
            foreach (var entry in visitsEl.EnumerateArray())
            {
                JsonContracts.Object(entry, EntryFields);
                var iEl = entry.GetProperty("index");
                if (iEl.ValueKind != JsonValueKind.Number || !iEl.TryGetInt32(out int i)
                    || i < 0 || i >= profile.Visits.Count || seen.Contains(i))
                    throw new ArgumentException("station visit index invalid or duplicate");
                seen.Add(i);

                var visit = profile.Visits[i];
                var nodeEl = entry.GetProperty("node_id");
                if (nodeEl.ValueKind != JsonValueKind.String || nodeEl.GetString() != visit.NodeId)
                    throw new ArgumentException($"station visit {i} does not match node and distance");
                var stationDistance = JsonContracts.NumberElement(entry.GetProperty("distance"), "station distance");
                var profileDistance = JsonContracts.Number(visit.Distance, "profile distance");
                if (!stationDistance.ValueEquals(profileDistance))
                    throw new ArgumentException($"station visit {i} does not match node and distance");

                var labelEl = entry.GetProperty("label");
                if (labelEl.ValueKind == JsonValueKind.Null) continue;
                if (labelEl.ValueKind != JsonValueKind.String)
                    throw new ArgumentException(LabelError);
                string label = labelEl.GetString()!;
                if (string.IsNullOrWhiteSpace(label) || label.Length > 32767)
                    throw new ArgumentException(LabelError);
                mapped[i] = label;
            }

            var output = new List<StationVisitLabel>(profile.Visits.Count);
            foreach (var v in profile.Visits)
                output.Add(new StationVisitLabel(v.Index, v.NodeId, v.Distance,
                    mapped.TryGetValue(v.Index, out var lab) ? lab : null));
            return new StationBinding(JsonContracts.Sha256Hex(raw), output);
        }
        catch (Exception exc) when (exc is JsonException or ArgumentException or FormatException
            or KeyNotFoundException or InvalidOperationException)
        {
            throw new ArgumentException($"cannot bind station labels: {exc.Message}", exc);
        }
    }

        private static bool StepsMatch(JsonElement el, IReadOnlyList<(string Link, string Direction)> steps)
    {
        if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() != steps.Count) return false;
        int i = 0;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            int count = 0;
            string? link = null, direction = null;
            foreach (var p in item.EnumerateObject())
            {
                count++;
                if (p.Name == "link_id" && p.Value.ValueKind == JsonValueKind.String) link = p.Value.GetString();
                else if (p.Name == "direction" && p.Value.ValueKind == JsonValueKind.String) direction = p.Value.GetString();
            }
            var (expectedLink, expectedDirection) = steps[i];
            if (count != 2 || link != expectedLink || direction != expectedDirection) return false;
            i++;
        }
        return true;
    }
}