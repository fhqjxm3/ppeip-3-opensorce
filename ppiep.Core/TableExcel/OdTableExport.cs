using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed record OdObject(string Handle, string Layer, string GeometryKind);

public sealed record OdRecord(
    string ObjectHandle, string RecordKey, string TableName,
    IReadOnlyDictionary<string, string?> Fields,
    bool IsBlockOccurrence, string? NestedPath);

public sealed record OdFilter(
    IReadOnlyList<string> Tables, bool AllTables,
    IReadOnlyList<string> Fields, bool AllFields,
    IReadOnlyList<string> Layers, bool AllLayers,
    IReadOnlyList<string> GeometryKinds, bool AllGeometry);

public sealed record OdTableRequest(
    IReadOnlyList<OdObject> Objects, IReadOnlyList<OdRecord> Records,
    OdFilter Filter, IReadOnlyDictionary<string, string>? SchemaMapping,
    string SourceRevision, string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record OdRow(
    string ObjectHandle, string RecordKey, string TableName,
    bool IsBlockOccurrence, string? NestedPath,
    IReadOnlyDictionary<string, string?> Values);

public sealed record OdTablePlan(
    IReadOnlyList<OdRow> Rows, IReadOnlyList<string> FilteredOut,
    IReadOnlyList<string> Errors, bool IdentityMapping, string SourceRevision);

public sealed record OdTableExportResult(
    OdTablePlan Plan, string TargetPath, string LineagePath, string Receipt);

public static class OdTableExporter
{
        public static OdTablePlan Plan(OdTableRequest req)
    {
        var errors = new List<string>();
        var filteredOut = new List<string>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision))
            errors.Add("STALE: source revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath))
            errors.Add("TARGET_CONFLICT: 대상 경로 명시 필수.");
        var f = req.Filter;
        if (f.Tables.Count == 0 && !f.AllTables)
            errors.Add("UNKNOWN_FILTER: 테이블 필터 명시 필수(전체는 AllTables 명시).");
        if (f.Fields.Count == 0 && !f.AllFields)
            errors.Add("UNKNOWN_FILTER: 필드 필터 명시 필수(전체는 AllFields 명시).");
        if (f.Layers.Count == 0 && !f.AllLayers)
            errors.Add("UNKNOWN_FILTER: 레이어 필터 명시 필수(전체는 AllLayers 명시).");
        if (f.GeometryKinds.Count == 0 && !f.AllGeometry)
            errors.Add("UNKNOWN_FILTER: 기하 필터 명시 필수(전체는 AllGeometry 명시).");
        var objByHandle = req.Objects.ToDictionary(o => o.Handle, StringComparer.Ordinal);
        var fieldSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rec in req.Records)
            foreach (var key in rec.Fields.Keys) fieldSet.Add(key);
        var fields = f.AllFields
            ? fieldSet.OrderBy(x => x, StringComparer.Ordinal).ToList()
            : f.Fields.Where(fieldSet.Contains).ToList();
        if (fields.Count == 0 && req.Records.Count > 0)
            errors.Add("UNKNOWN_FILTER: 필터 결과 출력 필드 0건.");
        bool identity = req.SchemaMapping == null || req.SchemaMapping.Count == 0;
        var rows = new List<OdRow>();
        foreach (var rec in req.Records)
        {
            if (!objByHandle.TryGetValue(rec.ObjectHandle, out var obj))
            { errors.Add($"ORPHAN_BINDING: 레코드 {rec.RecordKey} 객체 핸들 부재 — {rec.ObjectHandle}"); continue; }
            if (!f.AllTables && !f.Tables.Contains(rec.TableName))
            { filteredOut.Add($"FILTERED: {rec.RecordKey} 테이블 {rec.TableName} 제외."); continue; }
            if (!f.AllLayers && !f.Layers.Contains(obj.Layer))
            { filteredOut.Add($"FILTERED: {rec.RecordKey} 레이어 {obj.Layer} 제외."); continue; }
            if (!f.AllGeometry && !f.GeometryKinds.Contains(obj.GeometryKind))
            { filteredOut.Add($"FILTERED: {rec.RecordKey} 기하 {obj.GeometryKind} 제외."); continue; }
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var field in fields)
                values[field] = rec.Fields.TryGetValue(field, out var v) ? v : null;
            rows.Add(new OdRow(rec.ObjectHandle, rec.RecordKey, rec.TableName,
                rec.IsBlockOccurrence, rec.NestedPath, values));
        }
        return new OdTablePlan(rows, filteredOut, errors, identity, req.SourceRevision);
    }

        public static OdTableExportResult Export(OdTableRequest req)
    {
        var plan = Plan(req);
        if (plan.Errors.Count > 0)
            return new OdTableExportResult(plan, "", "", "");
        if (plan.Rows.Count == 0)
        {
            var errs = plan.Errors.Concat(new[] { "ORPHAN_BINDING: 출력 행 0건 — 필터 결과 레코드 없음." }).ToList();
            return new OdTableExportResult(plan with { Errors = errs }, "", "", "");
        }
        string target = req.TargetPath;
        if (File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                var errs = plan.Errors.Concat(new[] { "TARGET_CONFLICT: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수." }).ToList();
                return new OdTableExportResult(plan with { Errors = errs }, "", "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        var fieldNames = plan.Rows[0].Values.Keys.ToList();
        var headers = new List<string> { "ObjectHandle", "RecordKey", "TableName", "BlockOccurrence", "NestedPath" };
        foreach (var fn in fieldNames)
            headers.Add(!plan.IdentityMapping && req.SchemaMapping!.TryGetValue(fn, out var mapped) ? mapped : fn);
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N") + ".xlsx";
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("ODTable");
            for (int c = 0; c < headers.Count; c++) ws.Cell(1, c + 1).Value = headers[c];
            int r = 2;
            foreach (var row in plan.Rows)
            {
                ws.Cell(r, 1).Value = row.ObjectHandle;
                ws.Cell(r, 2).Value = row.RecordKey;
                ws.Cell(r, 3).Value = row.TableName;
                ws.Cell(r, 4).Value = row.IsBlockOccurrence ? "YES" : "NO";
                if (row.NestedPath != null) ws.Cell(r, 5).Value = row.NestedPath;
                int c = 6;
                foreach (var fn in fieldNames)
                {
                    if (row.Values.TryGetValue(fn, out var v) && v != null)
                        ws.Cell(r, c).Value = v;
                    c++;
                }
                r++;
            }
            var map = wb.AddWorksheet("대응표");
            map.Cell(1, 1).Value = "RecordKey"; map.Cell(1, 2).Value = "ObjectHandle";
            map.Cell(1, 3).Value = "Sheet"; map.Cell(1, 4).Value = "Row";
            int mr = 2;
            foreach (var row in plan.Rows)
            {
                map.Cell(mr, 1).Value = row.RecordKey;
                map.Cell(mr, 2).Value = row.ObjectHandle;
                map.Cell(mr, 3).Value = "ODTable";
                map.Cell(mr, 4).Value = mr;
                mr++;
            }
            ExcelTableDefaults.ApplyCenterAlignment(wb);
            wb.SaveAs(staging);
        }
        bool ok = true;
        using (var wb = new XLWorkbook(staging))
        {
            var ws = wb.Worksheet("ODTable");
            int r = 2;
            foreach (var row in plan.Rows)
            {
                if (ws.Cell(r, 2).GetString() != row.RecordKey || ws.Cell(r, 1).GetString() != row.ObjectHandle)
                { ok = false; break; }
                int c = 6;
                foreach (var fn in fieldNames)
                {
                    string expect = row.Values.TryGetValue(fn, out var v) ? v ?? "" : "";
                    string actual = ws.Cell(r, c).IsEmpty() ? "" : ws.Cell(r, c).GetString();
                    if (expect != actual) { ok = false; break; }
                    c++;
                }
                if (!ok) break;
                r++;
            }
            var lastMapRow = wb.Worksheet("대응표").LastRowUsed();
            if (ok && (lastMapRow == null || lastMapRow.RowNumber() != plan.Rows.Count + 1)) ok = false;
        }
        if (!ok)
        {
            File.Delete(staging);
            var errs = plan.Errors.Concat(new[] { "STAGING_MISMATCH: 재읽기 대조 실패 — staging 폐기, 대상 무변경." }).ToList();
            return new OdTableExportResult(plan with { Errors = errs }, "", "", "");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        string lineagePath = Path.Combine(Path.GetDirectoryName(target) ?? ".",
            Path.GetFileNameWithoutExtension(target) + "-lineage.json");
        string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.odtable-lineage.v1",
            ["sourceRevision"] = req.SourceRevision,
            ["target"] = target,
            ["stagingVerified"] = true,
            ["identityMapping"] = plan.IdentityMapping,
            ["note"] = "OD 불변 · record-grain 보존(동일 값 별도 레코드) · nested/occurrence 명시 · 자동 판독 capability 한계는 명세 기록",
            ["correspondence"] = plan.Rows.Select((row, idx) => new Dictionary<string, object?>
            {
                ["recordKey"] = row.RecordKey,
                ["objectHandle"] = row.ObjectHandle,
                ["sheet"] = "ODTable",
                ["row"] = idx + 2,
                ["blockOccurrence"] = row.IsBlockOccurrence,
                ["nestedPath"] = row.NestedPath,
            }).ToList(),
            ["filteredOut"] = plan.FilteredOut,
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(lineagePath, Encoding.UTF8.GetBytes(json));
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        string receipt = $"PLAN;EXPORT|record-grain rows={plan.Rows.Count}|distinctObjects={plan.Rows.Select(r => r.ObjectHandle).Distinct().Count()}|filteredOut={plan.FilteredOut.Count}|mapping={(plan.IdentityMapping ? "항등(기록)" : "명시")} |대응표OK|staging재읽기OK|OD불변|sha256={hash.Substring(0, 16)}";
        return new OdTableExportResult(plan, target, lineagePath, receipt);
    }
}