using System.Text.Json;

namespace ppiep.Core;

public sealed record ChainageOccurrence(Occurrence Base, string Length, string LengthSource, string StartDistance, string EndDistance);

public sealed record ChainageVisit(RouteVisit Base, string Distance);

public sealed record ChainageReport(
    string NetworkSha256, string RouteSha256, string LengthsSha256, string Revision,
    string DistanceUnit, string Basis, string StartDistance, string EndDistance,
    IReadOnlyList<ChainageOccurrence> Occurrences, IReadOnlyList<ChainageVisit> Visits,
    IReadOnlyList<MissingEndpoint> NetworkMissingEndpoints);

public static class ChainageCalculator
{
        public const string Note = "Declared lengths only; no calibration, station equations, elevations or hydraulic direction.";

    public static ChainageReport Calculate(byte[] networkRaw, byte[] routeRaw, byte[] lengthsRaw)
    {
        try
        {
            var path = RouteInspector.Inspect(networkRaw, routeRaw);
            if (path.Status != "CONNECTED") throw new ArgumentException("route is disconnected");
            using var doc = JsonContracts.Parse(lengthsRaw);
            var data = JsonContracts.Object(doc.RootElement,
                new[] { "network_sha256", "route_sha256", "distance_unit", "basis", "start_distance", "lengths" });
            if (JsonContracts.Text(data.GetProperty("network_sha256"), "network_sha256") != path.NetworkSha256
                || JsonContracts.Text(data.GetProperty("route_sha256"), "route_sha256") != path.RouteSha256)
                throw new ArgumentException("lengths file does not match network and route hashes");
            var unit = JsonContracts.Text(data.GetProperty("distance_unit"), "distance_unit");
            if (unit is not ("m" or "mm" or "cm" or "ft" or "in"))
                throw new ArgumentException("unsupported distance unit");
            var basis = JsonContracts.Text(data.GetProperty("basis"), "basis");
            if (basis != "DECLARED_PIPE_LENGTH")
                throw new ArgumentException("length basis must be DECLARED_PIPE_LENGTH");
            var start = JsonContracts.NumberElement(data.GetProperty("start_distance"), "start_distance");
            var lengthsArr = JsonContracts.Array(data.GetProperty("lengths"), "lengths");
            var selected = new HashSet<string>(path.Occurrences.Select(o => o.LinkId), StringComparer.Ordinal);
            var lengths = new Dictionary<string, (BigDecimal Value, string Source)>(StringComparer.Ordinal);
            foreach (var item in lengthsArr.EnumerateArray())
            {
                var obj = JsonContracts.Object(item, new[] { "link_id", "length", "source" });
                var link = JsonContracts.Id(obj.GetProperty("link_id"), "length link_id");
                var source = JsonContracts.Id(obj.GetProperty("source"), "length source");
                if (lengths.ContainsKey(link) || !selected.Contains(link))
                    throw new ArgumentException("duplicate or unselected length link");
                var value = JsonContracts.NumberElement(obj.GetProperty("length"), "length");
                if (value.Sign <= 0) throw new ArgumentException("length must be positive");
                lengths[link] = (value, source);
            }
            if (lengths.Count != selected.Count)
                throw new ArgumentException("length missing for selected link");

            var occurrences = new List<ChainageOccurrence>();
            var position = start;
            var distances = new List<string> { position.ToString() };
            foreach (var entry in path.Occurrences)
            {
                var (length, source) = lengths[entry.LinkId];
                var end = position.Add(length);
                occurrences.Add(new ChainageOccurrence(entry, length.ToString(), source, position.ToString(), end.ToString()));
                position = end;
                distances.Add(position.ToString());
            }
            var visits = path.Visits.Zip(distances, (v, d) => new ChainageVisit(v, d)).ToList();
            return new ChainageReport(path.NetworkSha256, path.RouteSha256, JsonContracts.Sha256Hex(lengthsRaw),
                path.Revision, unit, basis, start.ToString(), position.ToString(), occurrences, visits,
                path.NetworkMissingEndpoints);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ArgumentException($"cannot calculate chainage: {ex.Message}", ex);
        }
    }
}
