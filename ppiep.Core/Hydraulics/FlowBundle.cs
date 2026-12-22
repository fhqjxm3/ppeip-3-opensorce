using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace ppiep.Core;

public sealed record FlowLink(
    string Id, string From, string To, string Length,
    string? FromInvert, string? ToInvert,
    string? FromGround, string? ToGround,
    string? FromNodeInvert, string? ToNodeInvert)
{
        public string? Field(string key) => key switch
    {
        "from_invert" => FromInvert,
        "to_invert" => ToInvert,
        "from_ground" => FromGround,
        "to_ground" => ToGround,
        "from_node_invert" => FromNodeInvert,
        "to_node_invert" => ToNodeInvert,
        _ => throw new ArgumentException($"unknown field: {key}"),
    };
}

public sealed record FlowObservation(string Value, string Source);

public sealed class FlowNodeObservations
{
    public List<FlowObservation> Ground { get; } = new();
    public List<FlowObservation> NodeInvert { get; } = new();
}

public static class FlowBundle
{
    public sealed record Assembly(
        byte[] Network, byte[] Route, byte[] Lengths, byte[] Elevations,
        RouteReport RouteInfo, IReadOnlyDictionary<string, FlowNodeObservations> NodeObservations);

    public static Assembly Assemble(
        string digest,
        IReadOnlyList<FlowLink> records,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> locations,
        IReadOnlyList<(string LinkId, string Direction)> steps,
        string sheet, string unit, string start, string datum)
    {
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in records) { nodes.Add(r.From); nodes.Add(r.To); }
        var nodeArr = new JsonArray();
        foreach (var n in nodes.OrderBy(x => x, StringComparer.Ordinal))
            nodeArr.Add(new JsonObject { ["id"] = n });
        var linkArr = new JsonArray();
        foreach (var r in records)
            linkArr.Add(new JsonObject { ["id"] = r.Id, ["from"] = r.From, ["to"] = r.To });
        var networkObj = new JsonObject { ["revision"] = digest, ["nodes"] = nodeArr, ["links"] = linkArr };
        byte[] network = JsonCanonical.Serialize(networkObj);

        var (route, routeInfo) = FlowRoute.Make(network, steps);
        string nh = JsonContracts.Sha256Hex(network);
        string rh = JsonContracts.Sha256Hex(route);

        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in steps) selected.Add(s.LinkId);
        var byId = new Dictionary<string, FlowLink>(StringComparer.Ordinal);
        foreach (var r in records) byId[r.Id] = r;

        var lengthArr = new JsonArray();
        foreach (var link in selected.OrderBy(x => x, StringComparer.Ordinal))
            lengthArr.Add(new JsonObject
            {
                ["link_id"] = link,
                ["length"] = byId[link].Length,
                ["source"] = $"{sheet}!{locations[link]["length"]}",
            });
        var lengthsObj = new JsonObject
        {
            ["network_sha256"] = nh,
            ["route_sha256"] = rh,
            ["distance_unit"] = unit,
            ["basis"] = "DECLARED_PIPE_LENGTH",
            ["start_distance"] = start,
            ["lengths"] = lengthArr,
        };
        byte[] lengths = JsonCanonical.Serialize(lengthsObj);

        JsonNode? Measurement(string link, string key)
        {
            var v = byId[link].Field(key);
            return v is null ? null : new JsonObject { ["value"] = v, ["source"] = $"{sheet}!{locations[link][key]}" };
        }

        var selectedNodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in routeInfo.Visits) selectedNodes.Add(v.NodeId);
        var obs = new Dictionary<string, FlowNodeObservations>(StringComparer.Ordinal);
        foreach (var n in selectedNodes) obs[n] = new FlowNodeObservations();
        foreach (var r in records)
        {
            foreach (var end in new[] { ("from", r.From), ("to", r.To) })
            {
                string node = end.Item2;
                if (!selectedNodes.Contains(node)) continue;
                foreach (var field in new[] { "ground", "node_invert" })
                {
                    string key = $"{end.Item1}_{field}";
                    var value = r.Field(key);
                    if (value is null) continue;
                    var o = new FlowObservation(value, $"{sheet}!{locations[r.Id][key]}");
                    if (field == "ground") obs[node].Ground.Add(o); else obs[node].NodeInvert.Add(o);
                }
            }
        }

        var nodeValues = new JsonArray();
        foreach (var node in selectedNodes.OrderBy(x => x, StringComparer.Ordinal))
        {
            var entry = new JsonObject { ["node_id"] = node };
            foreach (var pair in new[] { ("ground", obs[node].Ground), ("node_invert", obs[node].NodeInvert) })
            {
                var list = pair.Item2;
                if (list.Count > 0)
                {
                    var first = BigDecimal.Parse(list[0].Value);
                    for (int i = 1; i < list.Count; i++)
                        if (!BigDecimal.Parse(list[i].Value).ValueEquals(first))
                            throw new ArgumentException($"conflicting {pair.Item1} observations for node {node}");
                    entry[pair.Item1] = new JsonObject
                    {
                        ["value"] = list[0].Value,
                        ["source"] = string.Join(", ", list.Select(o => o.Source)),
                    };
                }
                else entry[pair.Item1] = null;
            }
            nodeValues.Add(entry);
        }

        var elevLinkArr = new JsonArray();
        foreach (var link in selected.OrderBy(x => x, StringComparer.Ordinal))
            elevLinkArr.Add(new JsonObject
            {
                ["link_id"] = link,
                ["from_invert"] = Measurement(link, "from_invert"),
                ["to_invert"] = Measurement(link, "to_invert"),
            });
        var elevObj = new JsonObject
        {
            ["network_sha256"] = nh,
            ["route_sha256"] = rh,
            ["lengths_sha256"] = JsonContracts.Sha256Hex(lengths),
            ["vertical_datum"] = datum,
            ["vertical_unit"] = unit,
            ["nodes"] = nodeValues,
            ["links"] = elevLinkArr,
        };
        byte[] elevations = JsonCanonical.Serialize(elevObj);

        return new Assembly(network, route, lengths, elevations, routeInfo, obs);
    }
}
