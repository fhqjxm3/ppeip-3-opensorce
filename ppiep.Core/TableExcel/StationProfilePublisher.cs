using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed record StationRef(
    string StationId, double PhysicalDistance, string DisplayStation,
    double? Ground, double? Invert);

public enum ProfileColumn { StationId, PhysicalDistance, DisplayStation, Ground, Invert }

public sealed record StationProfileRequest(
    string RouteId, string RouteRevision, string Unit,
    IReadOnlyList<StationRef> Stations, IReadOnlyList<ProfileColumn> Schema,
    string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record StationRowBinding(string StationId, int Row, string DisplayStation, double PhysicalDistance);

public sealed record StationProfileResult(
    IReadOnlyList<StationRowBinding> Bindings, IReadOnlyList<string> UnresolvedCells,
    IReadOnlyList<string> Errors, string TargetPath, string ReceiptPath, string Receipt);

public static class StationProfilePublisher
{
    private static readonly ProfileColumn[] Required =
        { ProfileColumn.StationId, ProfileColumn.PhysicalDistance, ProfileColumn.DisplayStation };

        public static StationProfileResult Publish(StationProfileRequest req)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(req.RouteRevision))
            errors.Add("STALE_ROUTE: 노선 revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.Unit))
            errors.Add("UNKNOWN_UNIT: 단위 명시 필수.");
        if (req.Schema.Count == 0 || Required.Any(c => !req.Schema.Contains(c)))
            errors.Add("UNKNOWN_TEMPLATE: 스키마 명시 필수(StationId/PhysicalDistance/DisplayStation 포함).");
        if (req.Schema.Distinct().Count() != req.Schema.Count)
            errors.Add("UNKNOWN_TEMPLATE: 스키마 열 중복.");
        if (string.IsNullOrWhiteSpace(req.TargetPath))
            errors.Add("PATH_COLLISION: 대상 경로 명시 필수.");
        if (req.Stations.Count == 0)
            errors.Add("AMBIGUOUS_STATION: 측점 0건 — 생성 없음.");
        var dupId = req.Stations.GroupBy(s => s.StationId).Where(g => g.Count() > 1).ToList();
        foreach (var d in dupId)
            errors.Add($"AMBIGUOUS_STATION: stationId 중복 '{d.Key}' {d.Count()}건.");
        var dupDist = req.Stations.GroupBy(s => s.PhysicalDistance).Where(g => g.Count() > 1).ToList();
        foreach (var d in dupDist)
            errors.Add($"AMBIGUOUS_STATION: 물리거리 중복 {d.Key} — 측점 식별 모호.");
        if (errors.Count > 0)
            return new StationProfileResult(Array.Empty<StationRowBinding>(), Array.Empty<string>(), errors, "", "", "");
        string target = req.TargetPath;
        if (File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("PATH_COLLISION: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수.");
                return new StationProfileResult(Array.Empty<StationRowBinding>(), Array.Empty<string>(), errors, "", "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        var ordered = req.Stations.OrderBy(s => s.PhysicalDistance).ToList();
        var bindings = new List<StationRowBinding>();
        var unresolved = new List<string>();
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("종단");
            for (int c = 0; c < req.Schema.Count; c++)
                ws.Cell(1, c + 1).Value = req.Schema[c].ToString();
            int row = 2;
            foreach (var st in ordered)
            {
                for (int c = 0; c < req.Schema.Count; c++)
                {
                    var cell = ws.Cell(row, c + 1);
                    switch (req.Schema[c])
                    {
                        case ProfileColumn.StationId: cell.Value = st.StationId; break;
                        case ProfileColumn.PhysicalDistance: cell.Value = st.PhysicalDistance; break;
                        case ProfileColumn.DisplayStation: cell.Value = st.DisplayStation; break;
                        case ProfileColumn.Ground:
                            if (st.Ground != null) cell.Value = st.Ground.Value;
                            else unresolved.Add($"{st.StationId}:Ground=null(결측 — 가짜 값 금지)");
                            break;
                        case ProfileColumn.Invert:
                            if (st.Invert != null) cell.Value = st.Invert.Value;
                            else unresolved.Add($"{st.StationId}:Invert=null(결측 — 가짜 값 금지)");
                            break;
                    }
                }
                bindings.Add(new StationRowBinding(st.StationId, row, st.DisplayStation, st.PhysicalDistance));
                row++;
            }
            ExcelTableDefaults.ApplyCenterAlignment(wb);
            wb.SaveAs(target);
        }
        string receiptPath = Path.Combine(Path.GetDirectoryName(target) ?? ".",
            Path.GetFileNameWithoutExtension(target) + "-binding.json");
        string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.station-profile-binding.v1",
            ["routeId"] = req.RouteId,
            ["routeRevision"] = req.RouteRevision,
            ["unit"] = req.Unit,
            ["target"] = target,
            ["coverNote"] = "토피 계산식 UNKNOWN — 계산 경로 없음(null 유지)",
            ["bindings"] = bindings.Select(b => new Dictionary<string, object?>
            {
                ["stationId"] = b.StationId, ["row"] = b.Row,
                ["display"] = b.DisplayStation, ["physicalDistance"] = b.PhysicalDistance,
            }).ToList(),
            ["unresolvedCells"] = unresolved,
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(receiptPath, Encoding.UTF8.GetBytes(json));
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        string receipt = $"PUBLISH|stations={bindings.Count}|unresolved={unresolved.Count}|물리/표기분리|결측null|sha256={hash.Substring(0, 16)}|원본불변";
        return new StationProfileResult(bindings, unresolved, errors, target, receiptPath, receipt);
    }
}