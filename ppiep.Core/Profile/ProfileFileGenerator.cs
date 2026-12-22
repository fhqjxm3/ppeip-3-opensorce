using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed record ProfileRow(
    int VisitId, int OccurrenceIndex, string LinkId, string Direction,
    decimal Station, string NodeId,
    string? NodeInvert, string? EndInvert, string? Ground, string Datum);

public sealed record ProfileFileResult(
    byte[] Xlsx, string ReceiptJson, IReadOnlyList<ProfileRow> Rows,
    string SourceRevision, string RouteRevision);

public static class ProfileFileGenerator
{
        public static ProfileFileResult Generate(
        FlowSheetReader.ParsedSheet parsed,
        IReadOnlyList<(string LinkId, string Direction)> steps,
        string sheet, string unit, string start, string datum)
    {
        if (string.IsNullOrWhiteSpace(datum))
            throw new InvalidOperationException("UNKNOWN_DATUM: 수직 datum을 명시하세요(기본값 자동 채택 금지).");
        if (!decimal.TryParse(start, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal startDist))
            throw new InvalidOperationException("MISSING_CHAINAGE: 기준 거리(start)가 유한 숫자가 아닙니다.");
        if (unit != "m" && unit != "mm" && unit != "cm" && unit != "ft" && unit != "in")
            throw new ArgumentException("지원 단위: m/mm/cm/ft/in — 명시 필수.");
        if (steps.Count == 0)
            throw new ArgumentException("명시 경로 필수(자동 최단경로 선택 금지).");

        string digest = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(sheet + "|" + string.Join(",", steps.Select(s => s.LinkId + ":" + s.Direction))));
        FlowBundle.Assembly assembly;
        try
        {
            assembly = FlowBundle.Assemble(digest, parsed.Records, parsed.Locations, steps, sheet, unit, start, datum);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("AMBIGUOUS_ROUTE: 경로 검증 실패 — " + ex.Message, ex);
        }
        var report = assembly.RouteInfo;
        if (report.Breaks.Count > 0)
            throw new InvalidOperationException($"DISCONNECTED_ROUTE: 연속성断裂 {report.Breaks.Count}건 — 첫断裂 occ#{report.Breaks[0].AfterOccurrenceIndex} ({report.Breaks[0].EndNode} → {report.Breaks[0].NextStartNode}).");

        var byId = parsed.Records.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var occLength = new Dictionary<int, decimal>();
        foreach (var occ in report.Occurrences)
        {
            if (!byId.TryGetValue(occ.LinkId, out var link))
                throw new InvalidOperationException("AMBIGUOUS_ROUTE: 미지 링크 " + occ.LinkId);
            if (!decimal.TryParse(link.Length, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal len) || len < 0)
                throw new InvalidOperationException("MISSING_CHAINAGE: 링크 " + occ.LinkId + " 길이 누락/비유한.");
            occLength[occ.Index] = len;
        }
        var visitStation = new Dictionary<int, decimal>();
        decimal acc = startDist;
        foreach (var visit in report.Visits.OrderBy(v => v.Index))
        {
            visitStation[visit.Index] = acc;
            var next = report.Visits.FirstOrDefault(v => v.Index == visit.Index + 1);
            if (next != null)
            {
                var shared = visit.AdjacentOccurrenceIndices.Intersect(next.AdjacentOccurrenceIndices).ToList();
                if (shared.Count != 1)
                    throw new InvalidOperationException("AMBIGUOUS_PATH: 방문 간 occurrence 공유가 유일하지 않습니다(" + shared.Count + "건).");
                acc += occLength[shared[0]];
            }
        }

        foreach (var kv in assembly.NodeObservations)
        {
            foreach (var field in new[] { ("ground", kv.Value.Ground), ("node_invert", kv.Value.NodeInvert) })
            {
                var distinct = field.Item2.Select(o => o.Value).Distinct(StringComparer.Ordinal).ToList();
                if (distinct.Count > 1)
                    throw new InvalidOperationException($"NODE_OBSERVATION_CONFLICT: 노드 {kv.Key} {field.Item1} 상이 값 {distinct.Count}종 — 명시 해소 필요.");
            }
        }

        var rows = new List<ProfileRow>();
        foreach (var visit in report.Visits.OrderBy(v => v.Index))
        {
            string? nodeInvert = assembly.NodeObservations.TryGetValue(visit.NodeId, out var obs)
                ? obs.NodeInvert.FirstOrDefault()?.Value : null;
            string? ground = obs?.Ground.FirstOrDefault()?.Value;
            foreach (var occIdx in visit.AdjacentOccurrenceIndices.OrderBy(x => x))
            {
                var occ = report.Occurrences.First(o => o.Index == occIdx);
                var link = byId[occ.LinkId];
                string? endInvert = occ.StartNode == visit.NodeId ? link.FromInvert
                    : occ.EndNode == visit.NodeId ? link.ToInvert : null;
                rows.Add(new ProfileRow(visit.Index, occIdx, occ.LinkId, occ.Direction,
                    visitStation[visit.Index], visit.NodeId, nodeInvert, endInvert, ground, datum));
            }
        }

        byte[] xlsx;
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("종단");
            string[] headers = { "visit_id", "occurrence_index", "link_id", "direction", "station", "node_id", "node_invert", "end_invert", "ground", "datum" };
            for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];
            int r = 2;
            foreach (var row in rows)
            {
                ws.Cell(r, 1).Value = row.VisitId;
                ws.Cell(r, 2).Value = row.OccurrenceIndex;
                ws.Cell(r, 3).Value = row.LinkId;
                ws.Cell(r, 4).Value = row.Direction;
                ws.Cell(r, 5).Value = (double)row.Station;
                ws.Cell(r, 6).Value = row.NodeId;
                ws.Cell(r, 7).Value = row.NodeInvert ?? "";
                ws.Cell(r, 8).Value = row.EndInvert ?? "";
                ws.Cell(r, 9).Value = row.Ground ?? "";
                ws.Cell(r, 10).Value = row.Datum;
                r++;
            }
            ExcelTableDefaults.ApplyCenterAlignment(wb);
            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            xlsx = ms.ToArray();
        }

        var receipt = new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.profilefile.v1",
            ["feature"] = "G-328",
            ["sourceRevision"] = digest,
            ["networkSha256"] = report.NetworkSha256,
            ["routeSha256"] = report.RouteSha256,
            ["routeStatus"] = report.Status,
            ["distanceUnit"] = unit,
            ["distanceBasis"] = "DECLARED_PIPE_LENGTH",
            ["startDistance"] = start,
            ["datum"] = datum,
            ["rowCount"] = rows.Count,
            ["occurrences"] = report.Occurrences.Select(o => new Dictionary<string, object?>
            {
                ["index"] = o.Index, ["linkId"] = o.LinkId, ["direction"] = o.Direction,
                ["startNode"] = o.StartNode, ["endNode"] = o.EndNode,
            }).ToList(),
            ["visits"] = report.Visits.Select(v => new Dictionary<string, object?>
            {
                ["index"] = v.Index, ["nodeId"] = v.NodeId,
                ["adjacentOccurrences"] = v.AdjacentOccurrenceIndices.ToList(),
                ["otherIncidentLinks"] = v.OtherIncidentLinks.ToList(),
            }).ToList(),
            ["repeatedNodes"] = report.RepeatedNodes.Select(x => new Dictionary<string, object?>
            { ["nodeId"] = x.NodeId, ["visitIndices"] = x.VisitIndices.ToList() }).ToList(),
            ["repeatedLinks"] = report.RepeatedLinks.Select(x => new Dictionary<string, object?>
            { ["linkId"] = x.LinkId, ["occurrenceIndices"] = x.OccurrenceIndices.ToList() }).ToList(),
        };
        string receiptJson = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
        return new ProfileFileResult(xlsx, receiptJson, rows, digest, report.RouteSha256);
    }
}