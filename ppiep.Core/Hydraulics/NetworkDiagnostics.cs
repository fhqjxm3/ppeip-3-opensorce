using System.Text.Json;

namespace ppiep.Core;

public sealed record MissingEndpoint(string LinkId, string NodeId, string Endpoint);

public sealed record NetworkReport(
    string Revision,
    string SourceSha256,
    IReadOnlyList<IReadOnlyList<string>> Components,
    IReadOnlyList<IReadOnlyList<string>> ParallelLinks,
    IReadOnlyList<MissingEndpoint> MissingEndpoints,
    IReadOnlyList<string> SelfLoops,
    IReadOnlyList<string> IsolatedNodes);

public static class NetworkDiagnostics
{
    private sealed class LexListComparer : IComparer<List<string>>
    {
        public static readonly LexListComparer Instance = new();
        public int Compare(List<string>? x, List<string>? y)
        {
            int n = Math.Min(x!.Count, y!.Count);
            for (int i = 0; i < n; i++)
            {
                int c = string.CompareOrdinal(x[i], y[i]);
                if (c != 0) return c;
            }
            return x.Count.CompareTo(y.Count);
        }
    }

    public static NetworkReport Diagnose(byte[] networkRaw)
    {
        using var doc = JsonContracts.Parse(networkRaw);
        var data = JsonContracts.Object(doc.RootElement, new[] { "revision", "nodes", "links" });
        var revision = JsonContracts.Id(data.GetProperty("revision"), "revision");
        var nodesArr = data.GetProperty("nodes");
        var linksArr = data.GetProperty("links");
        if (nodesArr.ValueKind != JsonValueKind.Array || linksArr.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("nodes and links must be arrays");

        var nodes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var item in nodesArr.EnumerateArray())
        {
            var obj = JsonContracts.Object(item, new[] { "id" });
            var id = JsonContracts.Id(obj.GetProperty("id"), "node id");
            if (nodes.ContainsKey(id))
                throw new ArgumentException($"duplicate node id: {id}");
            nodes[id] = new HashSet<string>(StringComparer.Ordinal);
        }

        var links = new HashSet<string>(StringComparer.Ordinal);
        var missing = new List<MissingEndpoint>();
        var parallel = new Dictionary<(string A, string B), List<string>>();
        var loops = new List<string>();
        var attached = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in linksArr.EnumerateArray())
        {
            var obj = JsonContracts.Object(item, new[] { "id", "from", "to" });
            var id = JsonContracts.Id(obj.GetProperty("id"), "link id");
            if (!links.Add(id)) throw new ArgumentException($"duplicate link id: {id}");
            var a = JsonContracts.Id(obj.GetProperty("from"), "link from");
            var b = JsonContracts.Id(obj.GetProperty("to"), "link to");
            bool aPresent = nodes.ContainsKey(a), bPresent = nodes.ContainsKey(b);
            if (!aPresent) missing.Add(new MissingEndpoint(id, a, "from"));
            if (!bPresent) missing.Add(new MissingEndpoint(id, b, "to"));
            if (!aPresent || !bPresent) continue;
            attached.Add(a); attached.Add(b);
            nodes[a].Add(b); nodes[b].Add(a);
            var pair = string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
            if (!parallel.TryGetValue(pair, out var group)) { group = new List<string>(); parallel[pair] = group; }
            group.Add(id);
            if (a == b) loops.Add(id);
        }

        var unseen = new HashSet<string>(nodes.Keys, StringComparer.Ordinal);
        var components = new List<List<string>>();
        while (unseen.Count > 0)
        {
            var root = unseen.OrderBy(x => x, StringComparer.Ordinal).First();
            var queue = new Stack<string>();
            queue.Push(root);
            var component = new HashSet<string>(StringComparer.Ordinal);
            while (queue.Count > 0)
            {
                var node = queue.Pop();
                if (!component.Add(node)) continue;
                unseen.Remove(node);
                foreach (var other in nodes[node])
                    if (!component.Contains(other)) queue.Push(other);
            }
            components.Add(component.OrderBy(x => x, StringComparer.Ordinal).ToList());
        }
        components.Sort(LexListComparer.Instance);

        var parallelSorted = parallel.Values.Where(v => v.Count > 1)
            .Select(v => v.OrderBy(x => x, StringComparer.Ordinal).ToList())
            .OrderBy(v => v, LexListComparer.Instance)
            .ToList<IReadOnlyList<string>>();
        missing.Sort((x, y) =>
        {
            int c = string.CompareOrdinal(x.LinkId, y.LinkId);
            return c != 0 ? c : string.CompareOrdinal(x.Endpoint, y.Endpoint);
        });
        loops.Sort(string.CompareOrdinal);
        var isolated = nodes.Keys.Where(k => !attached.Contains(k)).OrderBy(x => x, StringComparer.Ordinal).ToList();

        return new NetworkReport(revision, JsonContracts.Sha256Hex(networkRaw),
            components, parallelSorted, missing, loops, isolated);
    }
}
