using System.Text.Json.Nodes;

namespace ppiep.Core;

public static class RouteReceipt
{
    public const string Note =
        "Explicit connectivity only; no route selection, chainage, elevations or hydraulic direction inferred.";

    public static byte[] Serialize(RouteReport r)
    {
        var root = new JsonObject
        {
            ["network_sha256"] = r.NetworkSha256,
            ["route_sha256"] = r.RouteSha256,
            ["revision"] = r.Revision,
            ["status"] = r.Status,
        };
        var nme = new JsonArray();
        foreach (var e in r.NetworkMissingEndpoints)
            nme.Add(new JsonObject { ["link_id"] = e.LinkId, ["node_id"] = e.NodeId, ["endpoint"] = e.Endpoint });
        root["network_missing_endpoints"] = nme;

        var occ = new JsonArray();
        foreach (var o in r.Occurrences)
            occ.Add(new JsonObject
            {
                ["index"] = o.Index, ["id"] = o.Id, ["link_id"] = o.LinkId,
                ["direction"] = o.Direction, ["start_node"] = o.StartNode, ["end_node"] = o.EndNode,
            });
        root["occurrences"] = occ;

        var vis = new JsonArray();
        foreach (var v in r.Visits)
        {
            var adj = new JsonArray(); foreach (var i in v.AdjacentOccurrenceIndices) adj.Add(i);
            var oth = new JsonArray(); foreach (var s in v.OtherIncidentLinks) oth.Add(s);
            vis.Add(new JsonObject
            {
                ["index"] = v.Index, ["node_id"] = v.NodeId,
                ["adjacent_occurrence_indices"] = adj, ["other_incident_links"] = oth,
            });
        }
        root["visits"] = vis;

        var brk = new JsonArray();
        foreach (var b in r.Breaks)
            brk.Add(new JsonObject { ["after_occurrence_index"] = b.AfterOccurrenceIndex, ["end_node"] = b.EndNode, ["next_start_node"] = b.NextStartNode });
        root["breaks"] = brk;

        var rn = new JsonArray();
        foreach (var x in r.RepeatedNodes)
        {
            var idx = new JsonArray(); foreach (var i in x.VisitIndices) idx.Add(i);
            rn.Add(new JsonObject { ["node_id"] = x.NodeId, ["visit_indices"] = idx });
        }
        root["repeated_nodes"] = rn;

        var rl = new JsonArray();
        foreach (var x in r.RepeatedLinks)
        {
            var idx = new JsonArray(); foreach (var i in x.OccurrenceIndices) idx.Add(i);
            rl.Add(new JsonObject { ["link_id"] = x.LinkId, ["occurrence_indices"] = idx });
        }
        root["repeated_links"] = rl;

        root["note"] = Note;
        return JsonCanonical.Serialize(root);
    }
}
