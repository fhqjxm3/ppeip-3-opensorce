using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum OffsetConvention { LeftNegativeRightPositive, AbsoluteDistance }

public enum OffsetBasis { Centerline, LeftEdge }

public enum TargetConflictPolicy { SeparateName, Replace }

public sealed record CrossSourceMapping(
    string Sheet, string StationIdColumn, string ChainageColumn, string CenterZColumn,
    int StartRow, int EndRow);

public sealed record CrossSectionRequest(
    string RouteId, CrossSourceMapping Mapping,
    double LeftWidth, double RightWidth, double GridStep, double Shift,
    OffsetConvention Convention, OffsetBasis Basis,
    string Unit, string Datum, string SourceRevision,
    string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record SectionPlan(
    string SectionId, string StationId, double Chainage,
    IReadOnlyList<double> Offsets, double? CenterZ, string CenterProvenance);

public sealed record CrossSectionResult(
    IReadOnlyList<SectionPlan> Sections, IReadOnlyList<string> Errors,
    string TargetPath, string ManifestPath, string Receipt);

public static class CrossSectionGenerator
{
        public static IReadOnlyList<string> Validate(CrossSectionRequest req)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision))
            errors.Add("STALE_ROUTE: source revision 명시 필수.");
        if (req.LeftWidth < 0 || req.RightWidth < 0)
            errors.Add("INVALID_WIDTH: 좌우 폭 음수 금지(양수·별도 저장).");
        if (req.LeftWidth + req.RightWidth <= 0)
            errors.Add("INVALID_WIDTH: 전체폭 L+R 양수 필수.");
        if (req.GridStep <= 0)
            errors.Add("INVALID_GRID: grid step 양수 필수(width/shift와 분리).");
        if (string.IsNullOrWhiteSpace(req.Unit))
            errors.Add("UNKNOWN_UNIT: 단위 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.Datum))
            errors.Add("UNKNOWN_DATUM: datum 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath))
            errors.Add("TARGET_CONFLICT: 대상 경로 명시 필수.");
        return errors;
    }

        public static CrossSectionResult Generate(string sourcePath, CrossSectionRequest req, bool sourceRoleCenter, string sourceDatum)
    {
        var errors = new List<string>(Validate(req));
        if (string.IsNullOrWhiteSpace(sourcePath))
            errors.Add("SOURCE_PATH_REQUIRED: 원본 INP 경로 명시 필수.");
        else if (!File.Exists(sourcePath))
            errors.Add($"SOURCE_NOT_FOUND: 원본 INP 파일이 없습니다 — '{sourcePath}'.");
        if (errors.Count > 0)
            return new CrossSectionResult(Array.Empty<SectionPlan>(), errors, "", "", "");
        string current = SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(sourcePath));
        if (!string.Equals(current, req.SourceRevision, StringComparison.Ordinal))
        {
            errors.Add("STALE_ROUTE: 원본 revision 불일치 — 생성 거절.");
            return new CrossSectionResult(Array.Empty<SectionPlan>(), errors, "", "", "");
        }
        string target = req.TargetPath;
        if (File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("TARGET_CONFLICT: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수.");
                return new CrossSectionResult(Array.Empty<SectionPlan>(), errors, "", "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        var stations = new List<(string Id, double Chainage, double? Z)>();
        using (var wb = SafeExcelWorkbook.OpenReadOnly(sourcePath))
        {
            var ws = wb.Worksheet(req.Mapping.Sheet);
            for (int row = req.Mapping.StartRow; row <= req.Mapping.EndRow; row++)
            {
                var idCell = ws.Cell(row, req.Mapping.StationIdColumn);
                var chCell = ws.Cell(row, req.Mapping.ChainageColumn);
                var zCell = ws.Cell(row, req.Mapping.CenterZColumn);
                if (idCell.IsEmpty() || chCell.IsEmpty()) continue;
                if (chCell.DataType != XLDataType.Number)
                { errors.Add($"행 {row}: chainage 숫자 아님 — 제외."); continue; }
                double? z = zCell.DataType == XLDataType.Number ? zCell.GetDouble() : (double?)null;
                stations.Add((idCell.GetString(), chCell.GetDouble(), z));
            }
        }
        if (stations.Count == 0)
            errors.Add("INVALID_SOURCE: 측점 0건 — 생성 없음.");
        var sections = new List<SectionPlan>();
        foreach (var st in stations)
        {
            var offsets = new List<double>();
            double total = req.LeftWidth + req.RightWidth;
            for (double d = 0; d <= total + 1e-9; d += req.GridStep)
            {
                double offset = req.Basis == OffsetBasis.Centerline
                    ? d - req.LeftWidth + req.Shift
                    : d + req.Shift;
                if (req.Convention == OffsetConvention.AbsoluteDistance)
                    offset = Math.Abs(offset);
                offsets.Add(Math.Round(offset, 9));
            }
            double? centerZ = null;
            string provenance = "중심 복사 없음(role/datum 불일치 또는 offset 0 부재) — NULL";
            bool hasZero = offsets.Any(o => Math.Abs(o) < 1e-9);
            if (sourceRoleCenter && string.Equals(sourceDatum, req.Datum, StringComparison.Ordinal) && hasZero && st.Z != null)
            {
                centerZ = st.Z;
                provenance = $"중심 복사: 원본 {req.Mapping.CenterZColumn}(role=center, datum={sourceDatum} 일치) station={st.Id}";
            }
            string sectionId = $"{req.RouteId}-SEC-{st.Id}";
            sections.Add(new SectionPlan(sectionId, st.Id, st.Chainage, offsets, centerZ, provenance));
        }
        string manifestPath = Path.Combine(Path.GetDirectoryName(target) ?? ".",
            Path.GetFileNameWithoutExtension(target) + "-manifest.json");
        using (var wb = new XLWorkbook())
        {
            foreach (var sec in sections)
            {
                string sheetName = sec.SectionId.Length > 31 ? sec.SectionId.Substring(0, 31) : sec.SectionId;
                var ws = wb.AddWorksheet(sheetName);
                ws.Cell(1, 1).Value = "alignment_id"; ws.Cell(1, 2).Value = req.RouteId;
                ws.Cell(2, 1).Value = "station_id"; ws.Cell(2, 2).Value = sec.StationId;
                ws.Cell(3, 1).Value = "section_id"; ws.Cell(3, 2).Value = sec.SectionId;
                ws.Cell(4, 1).Value = "source_revision"; ws.Cell(4, 2).Value = req.SourceRevision;
                ws.Cell(5, 1).Value = "left_width_m"; ws.Cell(5, 2).Value = req.LeftWidth;
                ws.Cell(6, 1).Value = "right_width_m"; ws.Cell(6, 2).Value = req.RightWidth;
                ws.Cell(7, 1).Value = "offset_axis"; ws.Cell(7, 2).Value = req.Basis + "/" + req.Convention;
                ws.Cell(8, 1).Value = "chain_interval_m"; ws.Cell(8, 2).Value = req.GridStep;
                ws.Cell(9, 1).Value = "unit"; ws.Cell(9, 2).Value = req.Unit;
                ws.Cell(10, 1).Value = "datum"; ws.Cell(10, 2).Value = req.Datum;
                ws.Cell(12, 1).Value = "offset_m"; ws.Cell(12, 2).Value = "z";
                int r = 13;
                foreach (double o in sec.Offsets)
                {
                    ws.Cell(r, 1).Value = o;
                    if (Math.Abs(o) < 1e-9 && sec.CenterZ != null) ws.Cell(r, 2).Value = sec.CenterZ.Value;
                    r++;
                }
            }
            ExcelTableDefaults.ApplyCenterAlignment(wb);
            wb.SaveAs(target);
        }
        string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.cross-section-manifest.v1",
            ["routeId"] = req.RouteId,
            ["sourceRevision"] = req.SourceRevision,
            ["target"] = target,
            ["convention"] = req.Convention.ToString(),
            ["basis"] = req.Basis.ToString(),
            ["offsetSemanticsNote"] = "전체 offset 의미(폭/추가 이동량) 미확정 — 원문 동일성 주장 없음",
            ["sections"] = sections.Select(s => new Dictionary<string, object?>
            {
                ["sectionId"] = s.SectionId, ["stationId"] = s.StationId, ["chainage"] = s.Chainage,
                ["offsetCount"] = s.Offsets.Count, ["centerZ"] = s.CenterZ, ["centerProvenance"] = s.CenterProvenance,
                ["unsampled"] = "NULL(보간 없음)",
            }).ToList(),
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(manifestPath, Encoding.UTF8.GetBytes(json));
        string targetHash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        string receipt = $"PUBLISH|sections={sections.Count}|target={Path.GetFileName(target)}|sha256={targetHash.Substring(0, 16)}|원본읽기전용|미표본NULL";
        return new CrossSectionResult(sections, errors, target, manifestPath, receipt);
    }
}