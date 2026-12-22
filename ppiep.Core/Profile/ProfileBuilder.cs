using System.Text.Json;

namespace ppiep.Core;

public sealed record ProfileMeasurement(string Value, string Source);

public sealed record ProfileOccurrence(
    ChainageOccurrence Base, string StartLinkEndpoint, string EndLinkEndpoint,
    ProfileMeasurement? StartLinkInvert, ProfileMeasurement? EndLinkInvert);

public sealed record ProfileVisit(
    ChainageVisit Base, ProfileMeasurement? Ground, ProfileMeasurement? NodeInvert,
    ProfileMeasurement? IncomingLinkInvert, ProfileMeasurement? OutgoingLinkInvert);

public sealed record MissingField(int VisitIndex, string Field);

public sealed record ProfileReport(
    string NetworkSha256, string RouteSha256, string LengthsSha256, string ElevationsSha256,
    string Revision, string DistanceUnit, string VerticalDatum, string VerticalUnit, string Basis,
    IReadOnlyList<ProfileVisit> Visits, IReadOnlyList<ProfileOccurrence> Occurrences,
    IReadOnlyList<MissingField> Missing, IReadOnlyList<MissingEndpoint> NetworkMissingEndpoints);

public static class ProfileBuilder
{
        public const string Note = "Declared elevations only; no interpolation, offset conversion, datum transformation or hydraulic analysis.";

        public static byte[] BuildJson(byte[] networkRaw, byte[] routeRaw, byte[] lengthsRaw, byte[] elevationsRaw) =>
        ProfileJson.Serialize(Build(networkRaw, routeRaw, lengthsRaw, elevationsRaw));

    public static ProfileReport Build(byte[] networkRaw, byte[] routeRaw, byte[] lengthsRaw, byte[] elevationsRaw)
    {
        try
        {
            var route = ChainageCalculator.Calculate(networkRaw, routeRaw, lengthsRaw);
            using var doc = JsonContracts.Parse(elevationsRaw);
            var data = JsonContracts.Object(doc.RootElement,
                new[] { "network_sha256", "route_sha256", "lengths_sha256", "vertical_datum", "vertical_unit", "nodes", "links" });
            if (JsonContracts.Text(data.GetProperty("network_sha256"), "network_sha256") != route.NetworkSha256)
                throw new ArgumentException("network_sha256 mismatch");
            if (JsonContracts.Text(data.GetProperty("route_sha256"), "route_sha256") != route.RouteSha256)
                throw new ArgumentException("route_sha256 mismatch");
            if (JsonContracts.Text(data.GetProperty("lengths_sha256"), "lengths_sha256") != route.LengthsSha256)
                throw new ArgumentException("lengths_sha256 mismatch");
            var datum = JsonContracts.Id(data.GetProperty("vertical_datum"), "vertical datum");
            var verticalUnit = JsonContracts.Text(data.GetProperty("vertical_unit"), "vertical_unit");
            if (verticalUnit is not ("m" or "mm" or "cm" or "ft" or "in"))
                throw new ArgumentException("unsupported vertical unit");
            var nodesArr = data.GetProperty("nodes");
            var linksArr = data.GetProperty("links");
            if (nodesArr.ValueKind != JsonValueKind.Array || linksArr.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("nodes and links must be arrays");

            var selectedNodes = new HashSet<string>(route.Visits.Select(v => v.Base.NodeId), StringComparer.Ordinal);
            var selectedLinks = new HashSet<string>(route.Occurrences.Select(o => o.Base.LinkId), StringComparer.Ordinal);

            ProfileMeasurement? Measurement(JsonElement item)
            {
                if (item.ValueKind == JsonValueKind.Null) return null;
                var obj = JsonContracts.Object(item, new[] { "value", "source" });
                JsonContracts.NumberElement(obj.GetProperty("value"), "elevation");
                return new ProfileMeasurement(obj.GetProperty("value").GetString()!,
                    JsonContracts.Id(obj.GetProperty("source"), "elevation source"));
            }

            var nodes = new Dictionary<string, (ProfileMeasurement? Ground, ProfileMeasurement? NodeInvert)>(StringComparer.Ordinal);
            foreach (var item in nodesArr.EnumerateArray())
            {
                var obj = JsonContracts.Object(item, new[] { "node_id", "ground", "node_invert" });
                var node = JsonContracts.Id(obj.GetProperty("node_id"), "node id");
                if (nodes.ContainsKey(node) || !selectedNodes.Contains(node))
                    throw new ArgumentException("duplicate or unselected elevation node");
                nodes[node] = (Measurement(obj.GetProperty("ground")), Measurement(obj.GetProperty("node_invert")));
            }
            var links = new Dictionary<string, (ProfileMeasurement? FromInvert, ProfileMeasurement? ToInvert)>(StringComparer.Ordinal);
            foreach (var item in linksArr.EnumerateArray())
            {
                var obj = JsonContracts.Object(item, new[] { "link_id", "from_invert", "to_invert" });
                var link = JsonContracts.Id(obj.GetProperty("link_id"), "link id");
                if (links.ContainsKey(link) || !selectedLinks.Contains(link))
                    throw new ArgumentException("duplicate or unselected elevation link");
                links[link] = (Measurement(obj.GetProperty("from_invert")), Measurement(obj.GetProperty("to_invert")));
            }

            var occurrences = new List<ProfileOccurrence>();
            foreach (var item in route.Occurrences)
            {
                links.TryGetValue(item.Base.LinkId, out var values);
                bool forward = item.Base.Direction == "FORWARD";
                var startInvert = forward ? values.FromInvert : values.ToInvert;
                var endInvert = forward ? values.ToInvert : values.FromInvert;
                occurrences.Add(new ProfileOccurrence(item,
                    forward ? "from" : "to", forward ? "to" : "from", startInvert, endInvert));
            }

            var visits = new List<ProfileVisit>();
            var missing = new List<MissingField>();
            for (int i = 0; i < route.Visits.Count; i++)
            {
                var visit = route.Visits[i];
                nodes.TryGetValue(visit.Base.NodeId, out var values);
                var incoming = i > 0 ? occurrences[i - 1].EndLinkInvert : null;
                var outgoing = i < occurrences.Count ? occurrences[i].StartLinkInvert : null;
                if (values.Ground == null) missing.Add(new MissingField(i, "ground"));
                if (values.NodeInvert == null) missing.Add(new MissingField(i, "node_invert"));
                if (i > 0 && incoming == null) missing.Add(new MissingField(i, "incoming_link_invert"));
                if (i < occurrences.Count && outgoing == null) missing.Add(new MissingField(i, "outgoing_link_invert"));
                visits.Add(new ProfileVisit(visit, values.Ground, values.NodeInvert, incoming, outgoing));
            }

            return new ProfileReport(route.NetworkSha256, route.RouteSha256, route.LengthsSha256,
                JsonContracts.Sha256Hex(elevationsRaw), route.Revision, route.DistanceUnit, datum, verticalUnit,
                route.Basis, visits, occurrences, missing, route.NetworkMissingEndpoints);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ArgumentException($"cannot build profile: {ex.Message}", ex);
        }
    }
}
