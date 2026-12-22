using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum SectionDimensionRole { Nominal, Inner, Outer, Unspecified }

public enum SectionValidationState { Valid, UnknownUnit, UnknownDimension, ParseError, DuplicateKey }

public sealed record SectionRowInput(
    string RowId, string SourceColumn, string RawToken, string QuantityKind,
    SectionDimensionRole Role, string? Unit, string Provenance,
    IReadOnlyDictionary<string, string?>? ExtraColumns);

public sealed record SectionOverride(
    string RowId, string Field, string NewRawValue, string Reason, string Scope, string BaseRevision);

public sealed record SectionFilePolicy(string EncodingToken, string Delimiter, string DecimalSeparator);

public sealed record SectionConfigRequest(
    string CatalogId, CatalogKind Category, string SchemaVersion, string BaseRevision,
    IReadOnlyList<SectionRowInput> Rows, IReadOnlyList<SectionOverride> Overrides,
    SectionFilePolicy FilePolicy);

public sealed record SectionTypedRow(
    string RowId, string SourceColumn, string RawToken, string QuantityKind,
    SectionDimensionRole Role, string Unit, double? Value, string Provenance,
    IReadOnlyDictionary<string, string?> ExtraColumns, SectionValidationState State);

public sealed record SectionStagedCatalog(
    string CatalogId, CatalogKind Category, string SchemaVersion, string NewRevision,
    IReadOnlyList<SectionTypedRow> ValidRows, IReadOnlyList<SectionTypedRow> ErrorRows,
    IReadOnlyList<string> OverrideLog, IReadOnlyList<string> Errors, string Receipt);

public static class SectionCatalogConfig
{
        public static SectionStagedCatalog Stage(SectionConfigRequest req)
    {
        var errors = new List<string>();
        var overrideLog = new List<string>();
        if (string.IsNullOrWhiteSpace(req.CatalogId)) errors.Add("DUPLICATE_KEY: catalog_id 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.SchemaVersion)) errors.Add("UNKNOWN_DIMENSION: schema_version 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.BaseRevision)) errors.Add("STALE_FILE: 기준 revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.FilePolicy.EncodingToken) ||
            string.IsNullOrWhiteSpace(req.FilePolicy.Delimiter) ||
            string.IsNullOrWhiteSpace(req.FilePolicy.DecimalSeparator))
            errors.Add("UNKNOWN_DIMENSION: 파일 정책(인코딩/구분자/소수점) 명시 필수.");
        string dec = req.FilePolicy.DecimalSeparator;
        if (dec != "." && dec != ",")
            errors.Add($"UNKNOWN_DIMENSION: 소수점 구분자 미지원 '{dec}' — 명시 정책만(. 또는 ,).");
        var valid = new List<SectionTypedRow>();
        var errorRows = new List<SectionTypedRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var overrides = new Dictionary<string, SectionOverride>(StringComparer.Ordinal);
        foreach (var ov in req.Overrides)
        {
            if (string.IsNullOrWhiteSpace(ov.Reason) || string.IsNullOrWhiteSpace(ov.Scope))
            { errors.Add($"UNKNOWN_DIMENSION: override {ov.RowId}/{ov.Field} 범위·사유 필수."); continue; }
            if (!string.Equals(ov.BaseRevision, req.BaseRevision, StringComparison.Ordinal))
            { errors.Add($"STALE_FILE: override {ov.RowId} 기준 revision 불일치 — 거절."); continue; }
            overrides[ov.RowId + "|" + ov.Field] = ov;
            overrideLog.Add($"OVERRIDE: {ov.RowId}/{ov.Field} → '{ov.NewRawValue}' 범위={ov.Scope} 사유={ov.Reason} 기준={ov.BaseRevision}");
        }
        foreach (var row in req.Rows)
        {
            string key = row.RowId + "|" + row.SourceColumn;
            if (!seen.Add(key))
            {
                errorRows.Add(new SectionTypedRow(row.RowId, row.SourceColumn, row.RawToken, row.QuantityKind,
                    row.Role, row.Unit ?? "", null, row.Provenance,
                    row.ExtraColumns ?? new Dictionary<string, string?>(), SectionValidationState.DuplicateKey));
                errors.Add($"DUPLICATE_KEY: ({row.RowId}, {row.SourceColumn}) 중복 — 오류행 분리.");
                continue;
            }
            string raw = row.RawToken;
            if (overrides.TryGetValue(row.RowId + "|value", out var ov)) raw = ov.NewRawValue;
            if (string.IsNullOrWhiteSpace(row.Unit))
            {
                errorRows.Add(new SectionTypedRow(row.RowId, row.SourceColumn, raw, row.QuantityKind,
                    row.Role, "", null, row.Provenance,
                    row.ExtraColumns ?? new Dictionary<string, string?>(), SectionValidationState.UnknownUnit));
                errors.Add($"UNKNOWN_DIMENSION: {key} 단위 미확인 — 계산 제외(행 보존).");
                continue;
            }
            if (row.Role == SectionDimensionRole.Unspecified)
            {
                errorRows.Add(new SectionTypedRow(row.RowId, row.SourceColumn, raw, row.QuantityKind,
                    row.Role, row.Unit!, null, row.Provenance,
                    row.ExtraColumns ?? new Dictionary<string, string?>(), SectionValidationState.UnknownDimension));
                errors.Add($"UNKNOWN_DIMENSION: {key} 치수 역할 미지정 — 계산 제외.");
                continue;
            }
            double? value = null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                string normalized = dec == "," ? raw.Replace(',', '.') : raw;
                if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                    value = v;
                else
                {
                    errorRows.Add(new SectionTypedRow(row.RowId, row.SourceColumn, raw, row.QuantityKind,
                        row.Role, row.Unit!, null, row.Provenance,
                        row.ExtraColumns ?? new Dictionary<string, string?>(), SectionValidationState.ParseError));
                    errors.Add($"UNKNOWN_DIMENSION: {key} raw '{raw}' 파싱 실패 — 오류행 분리.");
                    continue;
                }
            }
            valid.Add(new SectionTypedRow(row.RowId, row.SourceColumn, raw, row.QuantityKind,
                row.Role, row.Unit!, value, row.Provenance,
                row.ExtraColumns ?? new Dictionary<string, string?>(), SectionValidationState.Valid));
        }
        string newRevision = req.BaseRevision + "-s" + Guid.NewGuid().ToString("N").Substring(0, 8);
        string receipt = $"CONFIG;STAGE|catalog={req.CatalogId}|category={req.Category}|valid={valid.Count}|errorRows={errorRows.Count}|overrides={overrideLog.Count}|무쓰기|기존단면불변";
        return new SectionStagedCatalog(req.CatalogId, req.Category, req.SchemaVersion, newRevision,
            valid, errorRows, overrideLog, errors, receipt);
    }

        public static string Save(SectionStagedCatalog staged, string storePath, string expectedRevision)
    {
        if (staged.Errors.Count > 0 && staged.ValidRows.Count == 0)
            return "SAVE_REJECTED: 유효 행 0건 — 저장 거절(오류행은 보고서로만).";
        var revisions = new List<Dictionary<string, object?>>();
        if (File.Exists(storePath))
        {
            var existing = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(storePath));
            if (existing != null && existing.TryGetValue("revisions", out var rv) && rv is System.Text.Json.JsonElement arr)
                foreach (var el in arr.EnumerateArray())
                    revisions.Add(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(el.GetRawText())!);
            string latest = revisions.Count > 0 ? revisions[revisions.Count - 1]["revision"]?.ToString() ?? "" : "";
            if (revisions.Any(r => r["revision"]?.ToString() == staged.NewRevision))
                return "SAVE_IDEMPOTENT: 동일 revision 존재 — 무변경.";
            if (!string.Equals(latest, expectedRevision, StringComparison.Ordinal))
                return $"STALE_FILE: 저장소 최신 revision '{latest}' ≠ 기대 '{expectedRevision}' — 거절.";
        }
        revisions.Add(new Dictionary<string, object?>
        {
            ["revision"] = staged.NewRevision,
            ["catalogId"] = staged.CatalogId,
            ["category"] = staged.Category.ToString(),
            ["schemaVersion"] = staged.SchemaVersion,
            ["rows"] = staged.ValidRows.Select(r => new Dictionary<string, object?>
            {
                ["row_id"] = r.RowId, ["source_column"] = r.SourceColumn,
                ["raw_alias"] = r.RawToken, ["quantity_kind"] = r.QuantityKind,
                ["role"] = r.Role.ToString(), ["unit"] = r.Unit,
                ["value"] = r.Value,
                ["provenance"] = r.Provenance, ["validation_state"] = r.State.ToString(),
                ["extra_columns"] = r.ExtraColumns,
            }).ToList(),
            ["errorRows"] = staged.ErrorRows.Select(r => new Dictionary<string, object?>
            {
                ["row_id"] = r.RowId, ["source_column"] = r.SourceColumn,
                ["raw_alias"] = r.RawToken, ["state"] = r.State.ToString(),
            }).ToList(),
            ["overrideLog"] = staged.OverrideLog,
        });
        string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.section-catalog-store.v1",
            ["revisions"] = revisions,
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(storePath, Encoding.UTF8.GetBytes(json));
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(storePath));
        return $"SAVE_OK|revision={staged.NewRevision}|rows={staged.ValidRows.Count}|이전보존|readback sha256={hash.Substring(0, 16)}";
    }

        public static string DeriveExportPath(string storePath)
    {
        if (string.IsNullOrWhiteSpace(storePath)) return string.Empty;
        const string storeSuffix = "-store.json";
        string baseName = storePath.EndsWith(storeSuffix, StringComparison.OrdinalIgnoreCase)
            ? storePath.Substring(0, storePath.Length - storeSuffix.Length)
            : Path.Combine(Path.GetDirectoryName(storePath) ?? ".", Path.GetFileNameWithoutExtension(storePath));
        return baseName + ".csv";
    }

        public static string Export(SectionStagedCatalog staged, SectionFilePolicy policy,
        string targetPath, TargetConflictPolicy? conflictPolicy)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return "TARGET_CONFLICT: 대상 경로 명시 필수.";
        if (File.Exists(targetPath))
        {
            if (conflictPolicy == null)
                return "TARGET_CONFLICT: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수.";
            if (conflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(targetPath) ?? ".";
                string name = Path.GetFileNameWithoutExtension(targetPath);
                int n = 1;
                do { targetPath = Path.Combine(dir, $"{name}-{n}.csv"); n++; } while (File.Exists(targetPath));
            }
        }
        Encoding enc = policy.EncodingToken.ToUpperInvariant() switch
        {
            "UTF8" => new UTF8Encoding(false),
            "UTF8BOM" => new UTF8Encoding(true),
            _ => throw new InvalidDataException($"UNKNOWN_DIMENSION: 인코딩 미지원 '{policy.EncodingToken}' — 추측 금지."),
        };
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(policy.Delimiter, new[] { "row_id", "source_column", "raw_alias", "quantity_kind", "role", "unit", "value", "provenance", "validation_state" }));
        foreach (var r in staged.ValidRows.Concat(staged.ErrorRows))
        {
            string val = r.Value.HasValue ? r.Value.Value.ToString(CultureInfo.InvariantCulture) : "";
            if (policy.DecimalSeparator == "," && r.Value.HasValue)
                val = val.Replace('.', ',');
            sb.AppendLine(string.Join(policy.Delimiter, new[]
            {
                r.RowId, r.SourceColumn, r.RawToken, r.QuantityKind, r.Role.ToString(),
                r.Unit, val, r.Provenance, r.State.ToString(),
            }));
        }
        byte[] preamble = enc.GetPreamble();
        byte[] body = enc.GetBytes(sb.ToString());
        byte[] bytes = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);
        WBlockBatchEngine.AtomicWrite(targetPath, bytes);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(targetPath));
        return $"EXPORT_OK|rows={staged.ValidRows.Count + staged.ErrorRows.Count}|encoding={policy.EncodingToken}|delim='{policy.Delimiter}'|decimal='{policy.DecimalSeparator}'|저장과별개|sha256={hash.Substring(0, 16)}";
    }
}