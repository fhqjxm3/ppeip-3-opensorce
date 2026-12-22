using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum ParcelLinkStatus { Linked, Unlinked, Ambiguous }

public sealed record ParcelPolyline(string Handle, string Layer, int VertexCount, bool Closed);

public sealed record ParcelRecord(
    string ParcelKey, string Revision, IReadOnlyDictionary<string, string?> Fields);

public sealed record ParcelLink(string Handle, string ParcelKey);

public sealed record CadastreRequest(
    IReadOnlyList<ParcelPolyline> Polylines, IReadOnlyList<ParcelLink> Links,
    IReadOnlyList<ParcelRecord> Records, IReadOnlyList<string> Allowlist,
    IReadOnlyList<string> PermissionUndecided, string SourceRevision,
    string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record CadastreRow(
    string Handle, string? ParcelKey, ParcelLinkStatus Status,
    IReadOnlyDictionary<string, string?> Values, IReadOnlyList<string> NullFields);

public sealed record CadastrePlan(
    IReadOnlyList<CadastreRow> Rows, IReadOnlyList<string> ExcludedFieldNames,
    IReadOnlyList<string> MissingLinks, IReadOnlyList<string> AmbiguousLinks,
    IReadOnlyList<string> Errors, string SourceRevision);

public sealed record CadastreExportResult(
    CadastrePlan Plan, string TargetPath, string LineagePath, string Receipt);

public static class CadastreExporter
{
        public static CadastrePlan Plan(CadastreRequest req)
    {
        var errors = new List<string>();
        var missing = new List<string>();
        var ambiguous = new List<string>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision))
            errors.Add("STALE: source revision 명시 필수.");
        if (req.Allowlist.Count == 0)
            errors.Add("UNKNOWN_TEMPLATE: 허용 필드 allowlist 명시 필수(기본값 없음).");
        var byKey = new Dictionary<string, List<ParcelRecord>>(StringComparer.Ordinal);
        foreach (var rec in req.Records)
        {
            if (string.IsNullOrWhiteSpace(rec.ParcelKey))
            { errors.Add("ORPHAN_BINDING: parcel key 공백 레코드 — 미적격."); continue; }
            if (!byKey.TryGetValue(rec.ParcelKey, out var list))
            { list = new List<ParcelRecord>(); byKey[rec.ParcelKey] = list; }
            list.Add(rec);
        }
        var linkByKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var l in req.Links)
        {
            if (!linkByKey.TryGetValue(l.Handle, out var keys))
            { keys = new List<string>(); linkByKey[l.Handle] = keys; }
            keys.Add(l.ParcelKey);
        }
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        var undecided = new HashSet<string>(req.PermissionUndecided, StringComparer.Ordinal);
        foreach (var rec in req.Records)
            foreach (var field in rec.Fields.Keys)
                if (!req.Allowlist.Contains(field) || undecided.Contains(field))
                    excluded.Add(field);
        var rows = new List<CadastreRow>();
        foreach (var pl in req.Polylines)
        {
            if (!linkByKey.TryGetValue(pl.Handle, out var keys) || keys.Count == 0)
            {
                missing.Add($"MISSING_LINK: 폴리선 {pl.Handle} parcel key 연결 없음 — 빈 행(Unlinked).");
                rows.Add(new CadastreRow(pl.Handle, null, ParcelLinkStatus.Unlinked,
                    new Dictionary<string, string?>(), Array.Empty<string>()));
                continue;
            }
            if (keys.Count > 1)
            {
                ambiguous.Add($"AMBIGUOUS_LINK: 폴리선 {pl.Handle}에 연결 {keys.Count}건 — 행 제외(강제 병합 금지).");
                rows.Add(new CadastreRow(pl.Handle, null, ParcelLinkStatus.Ambiguous,
                    new Dictionary<string, string?>(), Array.Empty<string>()));
                continue;
            }
            string key = keys[0];
            if (!byKey.TryGetValue(key, out var recs) || recs.Count == 0)
            {
                missing.Add($"MISSING_LINK: key {key} 레코드 없음(폴리선 {pl.Handle}) — 빈 행(Unlinked).");
                rows.Add(new CadastreRow(pl.Handle, key, ParcelLinkStatus.Unlinked,
                    new Dictionary<string, string?>(), Array.Empty<string>()));
                continue;
            }
            if (recs.Count > 1)
            {
                ambiguous.Add($"AMBIGUOUS_LINK: key {key} 레코드 {recs.Count}건(폴리선 {pl.Handle}) — 행 제외.");
                rows.Add(new CadastreRow(pl.Handle, key, ParcelLinkStatus.Ambiguous,
                    new Dictionary<string, string?>(), Array.Empty<string>()));
                continue;
            }
            var rec = recs[0];
            if (!string.Equals(rec.Revision, req.SourceRevision, StringComparison.Ordinal))
            {
                errors.Add($"STALE: key {key} revision 불일치({rec.Revision} ≠ {req.SourceRevision}) — 동시 변경, 쓰기 미적용.");
                continue;
            }
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            var nulls = new List<string>();
            foreach (var field in req.Allowlist)
            {
                if (undecided.Contains(field)) continue;
                if (rec.Fields.TryGetValue(field, out var v))
                {
                    values[field] = v;
                    if (v == null) nulls.Add(field);
                }
                else nulls.Add(field);
            }
            rows.Add(new CadastreRow(pl.Handle, key, ParcelLinkStatus.Linked, values, nulls));
        }
        return new CadastrePlan(rows, excluded.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            missing, ambiguous, errors, req.SourceRevision);
    }

        public static CadastreExportResult Export(CadastreRequest req)
    {
        var plan = Plan(req);
        if (plan.Errors.Count > 0)
            return new CadastreExportResult(plan, "", "", "");
        if (plan.Rows.Count == 0)
        {
            var errs = plan.Errors.Concat(new[] { "ORPHAN_BINDING: 출력 행 0건 — 선택 폴리선 없음." }).ToList();
            return new CadastreExportResult(plan with { Errors = errs }, "", "", "");
        }
        if (string.IsNullOrWhiteSpace(req.TargetPath))
        {
            var errs = plan.Errors.Concat(new[] { "TARGET_CONFLICT: 대상 경로 명시 필수." }).ToList();
            return new CadastreExportResult(plan with { Errors = errs }, "", "", "");
        }
        string target = req.TargetPath;
        if (File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                var errs = plan.Errors.Concat(new[] { "TARGET_CONFLICT: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수." }).ToList();
                return new CadastreExportResult(plan with { Errors = errs }, "", "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        var headers = new List<string> { "Handle", "ParcelKey", "LinkStatus" };
        headers.AddRange(req.Allowlist.Where(f => !req.PermissionUndecided.Contains(f)));
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N") + ".xlsx";
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("지적정보");
            for (int c = 0; c < headers.Count; c++) ws.Cell(1, c + 1).Value = headers[c];
            int r = 2;
            foreach (var row in plan.Rows)
            {
                ws.Cell(r, 1).Value = row.Handle;
                if (row.ParcelKey != null) ws.Cell(r, 2).Value = row.ParcelKey;
                ws.Cell(r, 3).Value = row.Status.ToString();
                if (row.Status == ParcelLinkStatus.Linked)
                {
                    for (int c = 0; c < req.Allowlist.Count; c++)
                    {
                        string field = req.Allowlist[c];
                        if (req.PermissionUndecided.Contains(field)) continue;
                        if (row.Values.TryGetValue(field, out var v) && v != null)
                            ws.Cell(r, c + 4).Value = v;
                    }
                }
                r++;
            }
            ExcelTableDefaults.ApplyCenterAlignment(wb);
            wb.SaveAs(staging);
        }
        bool ok = true;
        using (var wb = new XLWorkbook(staging))
        {
            var ws = wb.Worksheet("지적정보");
            int r = 2;
            foreach (var row in plan.Rows)
            {
                if (ws.Cell(r, 1).GetString() != row.Handle || ws.Cell(r, 3).GetString() != row.Status.ToString())
                { ok = false; break; }
                string expectKey = row.ParcelKey ?? "";
                string actualKey = ws.Cell(r, 2).IsEmpty() ? "" : ws.Cell(r, 2).GetString();
                if (expectKey != actualKey) { ok = false; break; }
                if (row.Status == ParcelLinkStatus.Linked)
                {
                    for (int c = 0; c < req.Allowlist.Count; c++)
                    {
                        string field = req.Allowlist[c];
                        if (req.PermissionUndecided.Contains(field)) continue;
                        string expect = row.Values.TryGetValue(field, out var v) ? v ?? "" : "";
                        string actual = ws.Cell(r, c + 4).IsEmpty() ? "" : ws.Cell(r, c + 4).GetString();
                        if (expect != actual) { ok = false; break; }
                    }
                }
                if (!ok) break;
                r++;
            }
        }
        if (!ok)
        {
            File.Delete(staging);
            var errs = plan.Errors.Concat(new[] { "STAGING_MISMATCH: 재읽기 대조 실패 — staging 폐기, 대상 무변경." }).ToList();
            return new CadastreExportResult(plan with { Errors = errs }, "", "", "");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        string lineagePath = Path.Combine(Path.GetDirectoryName(target) ?? ".",
            Path.GetFileNameWithoutExtension(target) + "-lineage.json");
        string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.cadastre-lineage.v1",
            ["sourceRevision"] = req.SourceRevision,
            ["target"] = target,
            ["stagingVerified"] = true,
            ["note"] = "CAD/OD 불변 · 식별자 raw 보존 · 제외 로그는 필드명만(값 없음) · 권한 미정 필드 미출력",
            ["rows"] = plan.Rows.Select((row, idx) => new Dictionary<string, object?>
            {
                ["row"] = idx + 2,
                ["handle"] = row.Handle,
                ["parcelKey"] = row.ParcelKey,
                ["status"] = row.Status.ToString(),
                ["nullFields"] = row.NullFields,
            }).ToList(),
            ["excludedFieldNames"] = plan.ExcludedFieldNames,
            ["missingLinks"] = plan.MissingLinks,
            ["ambiguousLinks"] = plan.AmbiguousLinks,
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(lineagePath, Encoding.UTF8.GetBytes(json));
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        int linked = plan.Rows.Count(r => r.Status == ParcelLinkStatus.Linked);
        string receipt = $"PLAN;EXPORT|rows={plan.Rows.Count}|linked={linked}|unlinked={plan.Rows.Count(r => r.Status == ParcelLinkStatus.Unlinked)}|ambiguous={plan.Rows.Count(r => r.Status == ParcelLinkStatus.Ambiguous)}|제외필드={plan.ExcludedFieldNames.Count}(값없는로그)|staging재읽기OK|CAD/OD불변|sha256={hash.Substring(0, 16)}";
        return new CadastreExportResult(plan, target, lineagePath, receipt);
    }
}