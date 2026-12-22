using System.Text.Json.Nodes;

namespace ppiep.Core;

internal static class ProfileJson
{
    private static JsonNode? Measurement(ProfileMeasurement? m) =>
        m is null ? null : new JsonObject { ["value"] = m.Value, ["source"] = m.Source };

    private static JsonArray IntArray(System.Collections.Generic.IReadOnlyList<int> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(JsonValue.Create(v));
        return arr;
    }

    private static JsonArray StringArray(System.Collections.Generic.IReadOnlyList<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(JsonValue.Create(v));
        return arr;
    }

    public static byte[] Serialize(ProfileReport report)
    {
        var visits = new JsonArray();
        foreach (var v in report.Visits)
        {
            var route = v.Base.Base;
            visits.Add(new JsonObject
            {
                ["index"] = route.Index,
                ["node_id"] = route.NodeId,
                ["adjacent_occurrence_indices"] = IntArray(route.AdjacentOccurrenceIndices),
                ["other_incident_links"] = StringArray(route.OtherIncidentLinks),
                ["distance"] = v.Base.Distance,
                ["ground"] = Measurement(v.Ground),
                ["node_invert"] = Measurement(v.NodeInvert),
                ["incoming_link_invert"] = Measurement(v.IncomingLinkInvert),
                ["outgoing_link_invert"] = Measurement(v.OutgoingLinkInvert),
            });
        }

        var occurrences = new JsonArray();
        foreach (var o in report.Occurrences)
        {
            var chain = o.Base;
            var occ = chain.Base;
            occurrences.Add(new JsonObject
            {
                ["index"] = occ.Index,
                ["id"] = occ.Id,
                ["link_id"] = occ.LinkId,
                ["direction"] = occ.Direction,
                ["start_node"] = occ.StartNode,
                ["end_node"] = occ.EndNode,
                ["length"] = chain.Length,
                ["length_source"] = chain.LengthSource,
                ["start_distance"] = chain.StartDistance,
                ["end_distance"] = chain.EndDistance,
                ["start_link_endpoint"] = o.StartLinkEndpoint,
                ["end_link_endpoint"] = o.EndLinkEndpoint,
                ["start_link_invert"] = Measurement(o.StartLinkInvert),
                ["end_link_invert"] = Measurement(o.EndLinkInvert),
            });
        }

        var missing = new JsonArray();
        foreach (var m in report.Missing)
            missing.Add(new JsonObject { ["visit_index"] = m.VisitIndex, ["field"] = m.Field });

        var endpoints = new JsonArray();
        foreach (var e in report.NetworkMissingEndpoints)
            endpoints.Add(new JsonObject
            {
                ["link_id"] = e.LinkId,
                ["node_id"] = e.NodeId,
                ["endpoint"] = e.Endpoint,
            });

        var root = new JsonObject
        {
            ["network_sha256"] = report.NetworkSha256,
            ["route_sha256"] = report.RouteSha256,
            ["lengths_sha256"] = report.LengthsSha256,
            ["elevations_sha256"] = report.ElevationsSha256,
            ["revision"] = report.Revision,
            ["distance_unit"] = report.DistanceUnit,
            ["vertical_datum"] = report.VerticalDatum,
            ["vertical_unit"] = report.VerticalUnit,
            ["basis"] = report.Basis,
            ["visits"] = visits,
            ["occurrences"] = occurrences,
            ["missing"] = missing,
            ["network_missing_endpoints"] = endpoints,
            ["note"] = ProfileBuilder.Note,
        };
        return JsonCanonical.Serialize(root);
    }
}
