using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;

namespace ppiep.Core;

public static class FlowRoute
{
        public static (byte[] RouteRaw, RouteReport Inspection) Make(
        byte[] networkRaw, IReadOnlyList<(string LinkId, string Direction)> steps)
    {
        var diagnostics = NetworkDiagnostics.Diagnose(networkRaw);

        var occurrences = new JsonArray();
        for (int i = 0; i < steps.Count; i++)
        {
            occurrences.Add(new JsonObject
            {
                ["id"] = $"visit-{i + 1:D6}",
                ["link_id"] = steps[i].LinkId,
                ["direction"] = steps[i].Direction,
            });
        }

        var route = new JsonObject
        {
            ["network_sha256"] = JsonContracts.Sha256Hex(networkRaw),
            ["revision"] = diagnostics.Revision,
            ["occurrences"] = occurrences,
        };

        byte[] raw = JsonCanonical.Serialize(route);
        var inspection = RouteInspector.Inspect(networkRaw, raw);
        if (inspection.Status != "CONNECTED")
        {
            throw new ArgumentException($"route is disconnected: {BreaksRepr(inspection.Breaks)}");
        }
        return (raw, inspection);
    }

        private static string BreaksRepr(IReadOnlyList<RouteBreak> breaks)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < breaks.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            var b = breaks[i];
            sb.Append("{'after_occurrence_index': ").Append(b.AfterOccurrenceIndex)
              .Append(", 'end_node': '").Append(b.EndNode)
              .Append("', 'next_start_node': '").Append(b.NextStartNode).Append("'}");
        }
        sb.Append(']');
        return sb.ToString();
    }
}
