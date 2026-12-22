using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum FacilityKind { NumberBlock, TrapLine }

public enum FacilityRowGrain { OnePerFacility, OnePerBinding }

public sealed record FacilityItem(
    string Handle, FacilityKind Kind, string? NumberRaw,
    IReadOnlyDictionary<string, string?> Fields);

public sealed record FacilityBinding(string BlockHandle, string LineHandle);

public sealed record DrainageExportRequest(
    IReadOnlyList<FacilityItem> Items, IReadOnlyList<FacilityBinding> Bindings,
    FacilityRowGrain Grain, IReadOnlyList<string> FieldColumns,
    string SourceRevision, string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record DrainageRow(
    string BlockHandle, string? NumberRaw, string LineHandle,
    IReadOnlyDictionary<string, string?> Values);

public sealed record DrainageExportResult(
    IReadOnlyList<DrainageRow> Rows, IReadOnlyList<string> Orphans,
    IReadOnlyList<string> Duplicates, IReadOnlyList<string> Errors,
    string TargetPath, string LineagePath, string Receipt);

public static class DrainageExporter
{
        public static DrainageExportResult Export(DrainageExportRequest req)
    {
        var errors = new List<string>();
        var orphans = new List<string>();
        var duplicates = new List<string>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision))
            errors.Add("STALE: source revision 명시 필수.");
        if (req.FieldColumns.Count == 0)
            errors.Add("UNKNOWN_TEMPLATE: 출력 열 명시 필수(기본값 없음).");
        if (string.IsNullOrWhiteSpace(req.TargetPath))
            errors.Add("TARGET_CONFLICT: 대상 경로 명시 필수.");
        var byHandle = req.Items.ToDictionary(i => i.Handle, StringComparer.Ordinal);
        var validBindings = new List<FacilityBinding>();
        foreach (var b in req.Bindings)
        {
            if (!byHandle.TryGetValue(b.BlockHandle, out var blk) || blk.Kind != FacilityKind.NumberBlock)
            { errors.Add($"ORPHAN_BINDING: block 핸들 부재/종류 불일치 — {b.BlockHandle}"); continue; }
            if (!byHandle.TryGetValue(b.LineHandle, out var lin) || lin.Kind != FacilityKind.TrapLine)
            { errors.Add($"ORPHAN_BINDING: line 핸들 부재/종류 불일치 — {b.LineHandle}"); continue; }
            validBindings.Add(b);
        }
        var boundBlocks = new HashSet<string>(validBindings.Select(b => b.BlockHandle), StringComparer.Ordinal);
        var boundLines = new HashSet<string>(validBindings.Select(b => b.LineHandle), StringComparer.Ordinal);
        foreach (var i in req.Items)
        {
            if (i.Kind == FacilityKind.NumberBlock && !boundBlocks.Contains(i.Handle))
                orphans.Add($"ORPHAN_BINDING: 번호블록 {i.Handle}(번호 {i.NumberRaw ?? "null"}) binding 없음 — 행 제외.");
            if (i.Kind == FacilityKind.TrapLine && !boundLines.Contains(i.Handle))
                orphans.Add($"ORPHAN_BINDING: TrapLine {i.Handle} binding 없음 — 행 제외.");
        }
        var rows = new List<DrainageRow>();
        if (req.Grain == FacilityRowGrain.OnePerBinding)
        {
            foreach (var b in validBindings)
            {
                var blk = byHandle[b.BlockHandle];
                var lin = byHandle[b.LineHandle];
                var values = MergeRaw(blk.Fields, lin.Fields, req.FieldColumns);
                rows.Add(new DrainageRow(b.BlockHandle, blk.NumberRaw, b.LineHandle, values));
            }
        }
        else
        {
            foreach (var g in validBindings.GroupBy(b => b.BlockHandle))
            {
                if (g.Count() > 1)
                {
                    duplicates.Add($"AMBIGUOUS_JOIN: 시설 {g.Key}에 binding {g.Count()}건 — OnePerFacility 거절(OnePerBinding 명시 전환 가능).");
                    errors.Add($"AMBIGUOUS_JOIN: 시설 {g.Key} 다중 binding — grain 명시 선택 필요.");
                    continue;
                }
                var b = g.First();
                var blk = byHandle[b.BlockHandle];
                var lin = byHandle[b.LineHandle];
                rows.Add(new DrainageRow(b.BlockHandle, blk.NumberRaw, b.LineHandle, MergeRaw(blk.Fields, lin.Fields, req.FieldColumns)));
            }
        }
        if (errors.Count > 0)
            return new DrainageExportResult(rows, orphans, duplicates, errors, "", "", "");
        if (rows.Count == 0)
        {
            errors.Add("ORPHAN_BINDING: 출력 행 0건 — binding 없음(강제 조인 금지).");
            return new DrainageExportResult(rows, orphans, duplicates, errors, "", "", "");
        }
        string target = req.TargetPath;
        if (File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("TARGET_CONFLICT: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수.");
                return new DrainageExportResult(rows, orphans, duplicates, errors, "", "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N") + ".xlsx";
        var headers = new List<string> { "BlockHandle", "NumberRaw", "LineHandle" };
        headers.AddRange(req.FieldColumns);
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("배수설비");
            for (int c = 0; c < headers.Count; c++) ws.Cell(1, c + 1).Value = headers[c];
            int r = 2;
            foreach (var row in rows)
            {
                ws.Cell(r, 1).Value = row.BlockHandle;
                if (row.NumberRaw != null) ws.Cell(r, 2).Value = row.NumberRaw;
                ws.Cell(r, 3).Value = row.LineHandle;
                for (int c = 0; c < req.FieldColumns.Count; c++)
                {
                    if (row.Values.TryGetValue(req.FieldColumns[c], out var v) && v != null)
                        ws.Cell(r, c + 4).Value = v;
                }
                r++;
            }
            ExcelTableDefaults.ApplyCenterAlignment(wb);
            wb.SaveAs(staging);
        }
        bool stagingOk = true;
        using (var wb = new XLWorkbook(staging))
        {
            var ws = wb.Worksheet("배수설비");
            int r = 2;
            foreach (var row in rows)
            {
                if (ws.Cell(r, 1).GetString() != row.BlockHandle || ws.Cell(r, 3).GetString() != row.LineHandle)
                { stagingOk = false; break; }
                for (int c = 0; c < req.FieldColumns.Count; c++)
                {
                    string expect = row.Values.TryGetValue(req.FieldColumns[c], out var v) ? v ?? "" : "";
                    string actual = ws.Cell(r, c + 4).IsEmpty() ? "" : ws.Cell(r, c + 4).GetString();
                    if (expect != actual) { stagingOk = false; break; }
                }
                if (!stagingOk) break;
                r++;
            }
        }
        if (!stagingOk)
        {
            File.Delete(staging);
            errors.Add("STAGING_MISMATCH: 재읽기 대조 실패 — staging 폐기, 대상 무변경.");
            return new DrainageExportResult(rows, orphans, duplicates, errors, "", "", "");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        string lineagePath = Path.Combine(Path.GetDirectoryName(target) ?? ".",
            Path.GetFileNameWithoutExtension(target) + "-lineage.json");
        string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.drainage-lineage.v1",
            ["sourceRevision"] = req.SourceRevision,
            ["grain"] = req.Grain.ToString(),
            ["target"] = target,
            ["stagingVerified"] = true,
            ["note"] = "물리 연결/수량/BIM 확정 없음 — raw 보존, 명시 binding만",
            ["rows"] = rows.Select((row, idx) => new Dictionary<string, object?>
            {
                ["row"] = idx + 2,
                ["block"] = row.BlockHandle,
                ["numberRaw"] = row.NumberRaw,
                ["line"] = row.LineHandle,
            }).ToList(),
            ["orphans"] = orphans,
            ["duplicates"] = duplicates,
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(lineagePath, Encoding.UTF8.GetBytes(json));
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        string receipt = $"PUBLISH|rows={rows.Count}|orphans={orphans.Count}|duplicates={duplicates.Count}|grain={req.Grain}|staging재읽기OK|CAD불변|sha256={hash.Substring(0, 16)}";
        return new DrainageExportResult(rows, orphans, duplicates, errors, target, lineagePath, receipt);
    }

        private static Dictionary<string, string?> MergeRaw(
        IReadOnlyDictionary<string, string?> block, IReadOnlyDictionary<string, string?> line,
        IReadOnlyList<string> columns)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var c in columns)
            values[c] = block.TryGetValue(c, out var bv) && bv != null ? bv
                : line.TryGetValue(c, out var lv) ? lv : null;
        return values;
    }
}