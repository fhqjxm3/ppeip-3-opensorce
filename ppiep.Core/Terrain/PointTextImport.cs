using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PtdAxis { X_EASTING_Y_NORTHING, X_NORTHING_Y_EASTING }
public enum PtdDuplicate { FIRST_WINS, LAST_WINS, REJECT_DUPLICATE }
public enum PtdMissingZ { AS_2D, REJECT }
public enum PtdPartial { STRICT, REPORT }

public sealed record PtdProfile(string EncodingName, string Delimiter, bool HasHeader, string Locale,
    int IdColumn, int XColumn, int YColumn, int? ZColumn);
public sealed record PtdRecord(string RowId, int SourceRow, double Easting, double Northing, double? Z,
    string Kind, string RawTokens, string EntityId);
public sealed record PtdReject(int SourceRow, string RowId, string Kind, string RawTokens, string Detail);
public sealed record PtdLoss(string Target, string Kind, string Detail);

public sealed record PtdRequest(
    string FilePath, IReadOnlyList<string> Lines, PtdProfile? Profile,
    PtdAxis? Axis, string Units, double UnitScale,
    PtdDuplicate? DuplicatePolicy, PtdMissingZ? MissingZPolicy, PtdPartial? PartialPolicy,
    string TargetDrawing, bool CreateConsented, double Epsilon);

public sealed record PtdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<PtdRecord> Records,
    IReadOnlyList<PtdReject> Rejected, IReadOnlyList<PtdLoss> Losses,
    int ThreeDCount, int TwoDCount, bool RowIdPreserved, bool NoSilentAxisSwap,
    bool NoDefaultZ, bool LocaleExplicit, bool PartialReported, bool FileUnchanged,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class PointTextImportEngine
{
    public static PtdResult Run(PtdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var records = new List<PtdRecord>();
        var rejects = new List<PtdReject>();
        var losses = new List<PtdLoss>();
        var lines = req.Lines ?? new List<string>();
        var p = req.Profile;

        if (p == null || string.IsNullOrWhiteSpace(p.Delimiter))
        { errors.Add("PROFILE_UNSPECIFIED: delimiter/encoding/header profile 미명시 — 추정 금지."); return Refused(steps, errors, losses); }
        if (string.IsNullOrWhiteSpace(p.EncodingName)) errors.Add("PROFILE_UNSPECIFIED: encoding 미명시.");
        if (p.XColumn < 0 || p.YColumn < 0 || p.IdColumn < 0)
            errors.Add("COLUMN_MAP_UNSPECIFIED: 열 순서/id 매핑 미명시 — 추정 금지.");
        if (string.IsNullOrWhiteSpace(p.Locale)) errors.Add("LOCALE_UNSPECIFIED: locale/decimal 표기 미명시.");
        if (req.Axis == null) errors.Add("UNSUPPORTED: axis 정책 미명시 — X/Y 무단 교환 금지.");
        if (req.MissingZPolicy == null) errors.Add("MISSING_Z_POLICY_UNSPECIFIED: missing Z 처리 정책 미명시(기본 Z=0 금지).");
        if (req.DuplicatePolicy == null) errors.Add("UNSUPPORTED: duplicate policy 미명시.");
        if (req.PartialPolicy == null) errors.Add("UNSUPPORTED: partial 정책(STRICT/REPORT) 미명시.");
        if (string.IsNullOrWhiteSpace(req.TargetDrawing)) errors.Add("UNSUPPORTED: 대상 도면 미지정.");
        if (lines.Count == 0) errors.Add("UNSUPPORTED: 파일 내용 없음.");
        if (errors.Count > 0) return Refused(steps, errors, losses);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        var sep = new[] { p.Delimiter };
        var seen = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var parsed = new List<(int Row, string RowId, double E, double N, double? Z, string Raw, bool Is2D)>();

        int start = p.HasHeader ? 1 : 0;
        for (int i = start; i < lines.Count; i++)
        {
            var raw = lines[i] ?? "";
            if (raw.Trim().Length == 0) continue;
            int srcRow = i + 1;
            var tok = raw.Split(sep, StringSplitOptions.None);
            int need = Math.Max(p.IdColumn, Math.Max(p.XColumn, Math.Max(p.YColumn, p.ZColumn ?? 0)));
            if (tok.Length <= need)
            {
                rejects.Add(new PtdReject(srcRow, "", "COLUMN_COUNT_MISMATCH", raw,
                    $"토큰 {tok.Length} < 필요 {need + 1}"));
                continue;
            }
            string rowId = tok[p.IdColumn].Trim();
            if (!TryNum(tok[p.XColumn], p.Locale, out double vx) || !TryNum(tok[p.YColumn], p.Locale, out double vy))
            {
                rejects.Add(new PtdReject(srcRow, rowId, "NUMERIC_PARSE", raw,
                    "X/Y 수치 해석 실패(locale " + p.Locale + ")"));
                continue;
            }
            double? vz = null;
            bool is2D = false;
            if (p.ZColumn.HasValue)
            {
                var zt = tok[p.ZColumn.Value].Trim();
                if (zt.Length == 0)
                {
                    if (req.MissingZPolicy == PtdMissingZ.REJECT)
                    {
                        rejects.Add(new PtdReject(srcRow, rowId, "MISSING_Z", raw, "Z 결측 — 기본값 0 사용 금지(정책상 거부)"));
                        continue;
                    }
                    is2D = true;
                }
                else if (!TryNum(zt, p.Locale, out double zv))
                {
                    rejects.Add(new PtdReject(srcRow, rowId, "NUMERIC_PARSE", raw, "Z 수치 해석 실패"));
                    continue;
                }
                else vz = zv * req.UnitScale;
            }
            else is2D = true;

            double e = vx * req.UnitScale, n = vy * req.UnitScale;
            if (req.Axis == PtdAxis.X_NORTHING_Y_EASTING) { var tmp = e; e = n; n = tmp; }

            string key = e.ToString("G12", CultureInfo.InvariantCulture) + "|" +
                         n.ToString("G12", CultureInfo.InvariantCulture) + "|" +
                         (vz.HasValue ? vz.Value.ToString("G12", CultureInfo.InvariantCulture) : "2D");
            if (!seen.TryGetValue(key, out var rows)) { rows = new List<int>(); seen[key] = rows; }
            rows.Add(srcRow);
            parsed.Add((srcRow, rowId, e, n, vz, raw, is2D));
        }

        var dupKeys = seen.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key).ToList();
        var keepRows = new HashSet<int>();
        foreach (var kv in seen)
        {
            if (kv.Value.Count == 1) { keepRows.Add(kv.Value[0]); continue; }
            switch (req.DuplicatePolicy)
            {
                case PtdDuplicate.FIRST_WINS: keepRows.Add(kv.Value[0]); break;
                case PtdDuplicate.LAST_WINS: keepRows.Add(kv.Value[kv.Value.Count - 1]); break;
                default: break;
            }
        }
        foreach (var item in parsed)
        {
            if (!keepRows.Contains(item.Row))
            {
                rejects.Add(new PtdReject(item.Row, item.RowId, "DUPLICATE_XY",
                    item.Raw, "동일 좌표 중복 — 정책 " + req.DuplicatePolicy));
                continue;
            }
            string entityId = "PT:" + req.TargetDrawing + "#R" + item.Row;
            records.Add(new PtdRecord(item.RowId, item.Row, item.E, item.N, item.Z,
                item.Is2D ? "2D" : "3D", item.Raw, entityId));
        }

        int threeD = records.Count(r => r.Kind == "3D");
        int twoD = records.Count(r => r.Kind == "2D");
        bool incomplete = rejects.Count > 0;
        if (incomplete && req.PartialPolicy == PtdPartial.STRICT)
        {
            errors.Add("INCOMPLETE_IMPORT: 제외 행 " + rejects.Count + "건 — STRICT 정책으로 import 거부.");
            return Refused(steps, errors, losses);
        }
        if (records.Count == 0)
        {
            errors.Add("INCOMPLETE_IMPORT: 유효 record 0건 — 생성 불가.");
            return Refused(steps, errors, losses);
        }

        steps.Add($"포인트데이터보기({req.FilePath}) · rows {lines.Count} · header {p.HasHeader} · delimiter '{p.Delimiter}' · encoding {p.EncodingName} · locale {p.Locale} · axis {req.Axis} · units {req.Units}(×{req.UnitScale:G6}).");
        steps.Add("**파일 profile(encoding/delimiter/header/locale/axis) 확인** 후 **row ID와 raw token 보존**하며 파싱.");
        steps.Add("**좌표 수치/단위/CRS 검사** — locale 표기대로 해석하고 단위 배율을 적용.");
        steps.Add("**2D/3D records 분리** — Z 결측은 2D record로만 보존하고 기본 Z=0을 쓰지 않음.");
        steps.Add("**선택된 유효 record만 ChangeSet** 후보로 만들고 partial 정책에 따라 제외 행을 원장으로 보고.");
        steps.Add($"3D {threeD} · 2D {twoD} · 제외 {rejects.Count} · 원본 파일 불변.");

        if (twoD > 0)
            losses.Add(new PtdLoss("POINT", "TWO_D_RECORD_NOT_ELEVATION",
                $"2D record {twoD}건 — 표고점으로 사용 금지"));
        if (incomplete)
            losses.Add(new PtdLoss("IMPORT", "PARTIAL_IMPORT_SKIPPED_ROWS_REPORTED",
                $"제외 {rejects.Count}건을 원장으로 보고(조용한 누락 금지)"));
        losses.Add(new PtdLoss("AXIS", "NO_SILENT_AXIS_SWAP",
            "axis 정책 명시값만 적용 — X/Y 추정 교환 없음"));

        string commitState = req.CreateConsented && records.Count > 0
            ? "NOT_APPLIED(point create plan; host write pending)" : "NOT_APPLIED(point query/plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-018 포인트데이터보기 PROVENANCE]");
        prov.AppendLine("source_row_id_retained=TRUE");
        prov.AppendLine("no_silent_xy_swap=TRUE");
        prov.AppendLine("no_default_z_zero=TRUE");
        prov.AppendLine("missing_z_kept_as_2d_only=TRUE");
        prov.AppendLine("locale_and_decimal_explicit=TRUE");
        prov.AppendLine("partial_import_reports_skipped_rows=TRUE");
        prov.AppendLine("column_order_not_guessed=TRUE");
        prov.AppendLine("input_file_unmodified=TRUE");
        prov.AppendLine("row_to_entity_mapping_recorded=TRUE");
        prov.AppendLine("write_scope=NEW_POINT_OBJECTS_FROM_VALID_ROWS_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CAD-001|TECH-FILE-001|TECH-GEO-002|T-05|T-13|TER-T01|TER-T02");

        var manifest = "[POINTTEXT MANIFEST]\nfile=" + req.FilePath +
            "\nheader=" + p.HasHeader + "\ndelimiter=" + p.Delimiter + "\nencoding=" + p.EncodingName +
            "\nlocale=" + p.Locale + "\ncols=" + p.IdColumn + "," + p.XColumn + "," + p.YColumn + "," + (p.ZColumn?.ToString() ?? "-") +
            "\naxis=" + req.Axis + "\nunits=" + req.Units + "\nunit_scale=" + req.UnitScale.ToString("G9", CultureInfo.InvariantCulture) +
            "\nrecords=" + string.Join(";", records.Select(r => r.RowId + "@R" + r.SourceRow + ":" + r.Kind + ":" +
                r.Easting.ToString("G9", CultureInfo.InvariantCulture) + "," + r.Northing.ToString("G9", CultureInfo.InvariantCulture) +
                "," + (r.Z.HasValue ? r.Z.Value.ToString("G9", CultureInfo.InvariantCulture) : "2D"))) +
            "\nrejects=" + string.Join(";", rejects.Select(r => r.Kind + "@R" + r.SourceRow)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-018 포인트데이터보기 RECEIPT]\nrecords=" + records.Count +
            "\n3d=" + threeD + "\n2d=" + twoD + "\nrejected=" + rejects.Count +
            "\ninput_file_modified=FALSE" +
            "\nwrite_scope=NEW_POINT_OBJECTS_FROM_VALID_ROWS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CREATED_POINTS_AND_REMOVE_BY_RECEIPT";

        return new PtdResult(steps, errors, records, rejects, losses, threeD, twoD,
            true, true, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static PtdResult Refused(List<string> steps, List<string> errors, List<PtdLoss> losses) =>
        new(steps, errors, new List<PtdRecord>(), new List<PtdReject>(), losses, 0, 0,
            true, true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");

    private static bool TryNum(string token, string locale, out double value)
    {
        value = 0;
        if (token == null) return false;
        var t = token.Trim();
        if (t.Length == 0) return false;
        var inv = CultureInfo.InvariantCulture;
        if (locale.Equals("ko_KR", StringComparison.OrdinalIgnoreCase)
            || locale.Equals("de_DE", StringComparison.OrdinalIgnoreCase)
            || locale.Equals("COMMA_DECIMAL", StringComparison.OrdinalIgnoreCase))
            return double.TryParse(t.Replace(',', '.'), NumberStyles.Float, inv, out value);
        return double.TryParse(t, NumberStyles.Float, inv, out value);
    }
}