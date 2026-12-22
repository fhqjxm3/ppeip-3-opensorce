using System.Text.Json;

namespace ppiep.Core;

public sealed record Occurrence(int Index, string Id, string LinkId, string Direction, string StartNode, string EndNode);

public sealed record RouteVisit(int Index, string NodeId, IReadOnlyList<int> AdjacentOccurrenceIndices, IReadOnlyList<string> OtherIncidentLinks);

public sealed record RouteBreak(int AfterOccurrenceIndex, string EndNode, string NextStartNode);

public sealed record RepeatedNode(string NodeId, IReadOnlyList<int> VisitIndices);

public sealed record RepeatedLink(string LinkId, IReadOnlyList<int> OccurrenceIndices);

public sealed record RouteReport(
    string NetworkSha256, string RouteSha256, string Revision, string Status,
    IReadOnlyList<MissingEndpoint> NetworkMissingEndpoints,
    IReadOnlyList<Occurrence> Occurrences, IReadOnlyList<RouteVisit> Visits,
    IReadOnlyList<RouteBreak> Breaks,
    IReadOnlyList<RepeatedNode> RepeatedNodes, IReadOnlyList<RepeatedLink> RepeatedLinks);

public static class RouteInspector
{
    public static RouteReport Inspect(byte[] networkRaw, byte[] routeRaw)
    {
        try
        {
            using var networkDoc = JsonContracts.Parse(networkRaw);
            using var routeDoc = JsonContracts.Parse(routeRaw);
            var diagnostics = NetworkDiagnostics.Diagnose(networkRaw);
            var route = JsonContracts.Object(routeDoc.RootElement, new[] { "network_sha256", "revision", "occurrences" });
            var digest = JsonContracts.Sha256Hex(networkRaw);
            var expectedEl = route.GetProperty("network_sha256");
            var expected = expectedEl.ValueKind == JsonValueKind.String ? expectedEl.GetString() : null;
            if (expected == null || !JsonContracts.IsSha256(expected) || expected.ToLowerInvariant() != digest)
                throw new ArgumentException("network hash mismatch");
            var revEl = route.GetProperty("revision");
            if (revEl.ValueKind != JsonValueKind.String || revEl.GetString() != diagnostics.Revision)
                throw new ArgumentException("network revision mismatch");
            var entriesEl = route.GetProperty("occurrences");
            if (entriesEl.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("occurrences must be a nonempty array of at most 100000 entries");
            var entries = entriesEl.EnumerateArray().ToList();
            if (entries.Count < 1 || entries.Count > 100000)
                throw new ArgumentException("occurrences must be a nonempty array of at most 100000 entries");

            var nodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var n in networkDoc.RootElement.GetProperty("nodes").EnumerateArray())
                nodes.Add(n.GetProperty("id").GetString()!);
            var links = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var link in networkDoc.RootElement.GetProperty("links").EnumerateArray())
                links[link.GetProperty("id").GetString()!] = link;
            var adjacency = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var link in links.Values)
            {
                var from = link.GetProperty("from").GetString()!;
                var to = link.GetProperty("to").GetString()!;
                if (nodes.Contains(from) && nodes.Contains(to))
                {
                    var id = link.GetProperty("id").GetString()!;
                    if (!adjacency.TryGetValue(from, out var af)) { af = new HashSet<string>(StringComparer.Ordinal); adjacency[from] = af; }
                    if (!adjacency.TryGetValue(to, out var at)) { at = new HashSet<string>(StringComparer.Ordinal); adjacency[to] = at; }
                    af.Add(id); at.Add(id);
                }
            }

            var occurrences = new List<Occurrence>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var linkVisits = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int index = 0; index < entries.Count; index++)
            {
                var obj = JsonContracts.Object(entries[index], new[] { "id", "link_id", "direction" });
                var ident = JsonContracts.Id(obj.GetProperty("id"), "occurrence id");
                var linkId = JsonContracts.Id(obj.GetProperty("link_id"), "link id");
                if (!seen.Add(ident)) throw new ArgumentException("duplicate occurrence id");
                var direction = obj.GetProperty("direction").ValueKind == JsonValueKind.String ? obj.GetProperty("direction").GetString() : null;
                if (direction != "FORWARD" && direction != "REVERSE")
                    throw new ArgumentException("direction must be FORWARD or REVERSE");
                if (!links.TryGetValue(linkId, out var link)
                    || !nodes.Contains(link.GetProperty("from").GetString()!)
                    || !nodes.Contains(link.GetProperty("to").GetString()!))
                    throw new ArgumentException($"unknown link or endpoint: {linkId}");
                var from = link.GetProperty("from").GetString()!;
                var to = link.GetProperty("to").GetString()!;
                var (start, end) = direction == "FORWARD" ? (from, to) : (to, from);
                occurrences.Add(new Occurrence(index, ident, linkId, direction!, start, end));
                if (!linkVisits.TryGetValue(linkId, out var lv)) { lv = new List<int>(); linkVisits[linkId] = lv; }
                lv.Add(index);
            }

            var breaks = new List<RouteBreak>();
            var visits = new List<RouteVisit>();
            void Visit(string node, int[] adjacent) =>
                visits.Add(new RouteVisit(visits.Count, node, adjacent, Array.Empty<string>()));
            Visit(occurrences[0].StartNode, new[] { 0 });
            for (int index = 0; index < occurrences.Count; index++)
            {
                var entry = occurrences[index];
                var following = index + 1 < occurrences.Count ? occurrences[index + 1] : null;
                if (following != null && entry.EndNode == following.StartNode)
                {
                    Visit(entry.EndNode, new[] { index, index + 1 });
                }
                else
                {
                    Visit(entry.EndNode, new[] { index });
                    if (following != null)
                    {
                        breaks.Add(new RouteBreak(index, entry.EndNode, following.StartNode));
                        Visit(following.StartNode, new[] { index + 1 });
                    }
                }
            }

            var nodeVisits = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < visits.Count; i++)
            {
                var item = visits[i];
                if (!nodeVisits.TryGetValue(item.NodeId, out var nv)) { nv = new List<int>(); nodeVisits[item.NodeId] = nv; }
                nv.Add(item.Index);
                var used = new HashSet<string>(item.AdjacentOccurrenceIndices.Select(ix => occurrences[ix].LinkId), StringComparer.Ordinal);
                adjacency.TryGetValue(item.NodeId, out var incident);
                var other = (incident ?? new HashSet<string>(StringComparer.Ordinal))
                    .Where(x => !used.Contains(x)).OrderBy(x => x, StringComparer.Ordinal).ToList();
                visits[i] = item with { OtherIncidentLinks = other };
            }

            var repeatedNodes = nodeVisits.Where(kv => kv.Value.Count > 1)
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new RepeatedNode(kv.Key, kv.Value)).ToList();
            var repeatedLinks = linkVisits.Where(kv => kv.Value.Count > 1)
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new RepeatedLink(kv.Key, kv.Value)).ToList();

            return new RouteReport(digest, JsonContracts.Sha256Hex(routeRaw), diagnostics.Revision,
                breaks.Count > 0 ? "DISCONNECTED" : "CONNECTED",
                diagnostics.MissingEndpoints, occurrences, visits, breaks, repeatedNodes, repeatedLinks);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ArgumentException($"cannot inspect route: {ex.Message}", ex);
        }
    }
}
