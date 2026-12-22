using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum E2pWidthMeaning { UNSPECIFIED, FULL_DISPLAY_WIDTH, PHYSICAL_OD }
public enum E2pMissingWidthPolicy { UNSPECIFIED, EXCLUDE_SEGMENT, FAIL_ALL }
public enum E2pCapPolicy { UNSPECIFIED, CAP_NONE, CAP_FLAT }
public enum E2pMode { CREATE }

public sealed record E2pPoint(double X, double Y);
public sealed record E2pRow(string RowKey, IReadOnlyList<E2pPoint> Centerline,
    double? PhysicalOd, double? DisplayWidth, string Unit);

public sealed record E2pOffset(string RowKey, string Side, string Lineage,
    IReadOnlyList<E2pPoint> Points, bool SelfIntersecting, bool MiterLimited, string Detail);
public sealed record E2pLoss(string RowKey, string Kind, string Detail);

public sealed record E2pRequest(
    string ExpectedRevision, string WorkbookRevision, string WorkbookName, string SheetName,
    IReadOnlyList<E2pRow> Rows, E2pWidthMeaning WidthMeaning, bool WidthMeaningExplicit,
    bool PhysicalOdIntentExplicit, string PhysicalOdIntent,
    E2pMissingWidthPolicy MissingPolicy, bool MissingPolicyExplicit,
    double MiterLimit, double SharpTurnDeg, E2pCapPolicy CapPolicy, bool CapPolicyExplicit,
    double UnitToDrawingFactor, bool UnitExplicit, E2pMode Mode, bool CreateConsented);

public sealed record E2pResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<E2pOffset> Offsets,
    IReadOnlyList<E2pLoss> Losses, int CreatedObjectCount, bool ExcelImmutable, bool OriginalRowsPreserved,
    bool WidthNeverInvented, bool MissingPolicySeparated, bool NoPlacementBeforeMiterCheck, bool OffsetInvalid,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class Excel2PipeOutlineEngine
{
    public static E2pResult Run(E2pRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var offsets = new List<E2pOffset>();
        var losses = new List<E2pLoss>();
        var rows = req.Rows ?? new List<E2pRow>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.WorkbookRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: 워크북 revision '{req.WorkbookRevision}' ≠ '{req.ExpectedRevision}' — 재스냅샷 필요.");
        if (string.IsNullOrWhiteSpace(req.WorkbookName) || string.IsNullOrWhiteSpace(req.SheetName))
            errors.Add("UNSUPPORTED: 워크북/시트 미지정.");
        if (!req.WidthMeaningExplicit || req.WidthMeaning == E2pWidthMeaning.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 폭 의미(FULL_DISPLAY_WIDTH|PHYSICAL_OD) 미명시 — 외경과 표시폭 혼동 금지.");
        if (req.WidthMeaning == E2pWidthMeaning.PHYSICAL_OD && (!req.PhysicalOdIntentExplicit || string.IsNullOrWhiteSpace(req.PhysicalOdIntent)))
            errors.Add("UNSUPPORTED: 물리 OD 사용 의도 미명시 — OD→표시폭 임의 변환 금지.");
        if (!req.MissingPolicyExplicit || req.MissingPolicy == E2pMissingWidthPolicy.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 폭 결손 정책 미명시 — 제외/전체실패 중 선택 필요.");
        if (!req.CapPolicyExplicit || req.CapPolicy == E2pCapPolicy.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 개방 끝단 정책 미명시 — 급곡선·자기교차·끝단은 별도 정책.");
        if (!req.UnitExplicit || req.UnitToDrawingFactor <= 0)
            errors.Add("UNSUPPORTED: 단위/도면 배율 미명시 — 정규화 불가.");
        if (!req.CreateConsented) errors.Add("CREATE_CONSENT_REQUIRED: 외곽·보조선 생성은 명시 동의 필요.");
        if (rows.Count == 0) errors.Add("UNSUPPORTED: 워크북 행 없음.");

        bool widthMissingAny = rows.Any(r => r != null &&
            !(EffectiveWidth(r, req.WidthMeaning).HasValue));
        if (widthMissingAny && req.MissingPolicy == E2pMissingWidthPolicy.FAIL_ALL)
            errors.Add("MISSING_WIDTH: 폭 결손 행이 존재하고 정책이 FAIL_ALL — 전체 실패(부분 생성 금지).");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        double f = req.UnitToDrawingFactor;
        bool offsetInvalid = false;

        foreach (var row in rows)
        {
            if (row == null) continue;
            double? w = EffectiveWidth(row, req.WidthMeaning);
            if (!w.HasValue)
            {
                losses.Add(new E2pLoss(row.RowKey, "MISSING_WIDTH",
                    "폭 결손 — 정책 EXCLUDE_SEGMENT에 따라 구간 제외(임의 폭 생성 금지)"));
                continue;
            }
            var pts = row.Centerline ?? new List<E2pPoint>();
            if (pts.Count < 2)
            {
                losses.Add(new E2pLoss(row.RowKey, "OFFSET_INVALID", "중심선 점 2개 미만 — 분할 불가"));
                offsetInvalid = true;
                continue;
            }
            var scaled = pts.Select(p => new E2pPoint(p.X * f, p.Y * f)).ToList();
            double half = w.Value * f / 2.0;

            var left = BuildOffset(row.RowKey, scaled, half, true, req, out bool leftMiter, out bool leftSharp);
            var right = BuildOffset(row.RowKey, scaled, half, false, req, out bool rightMiter, out bool rightSharp);

            bool leftSelf = SelfIntersects(left);
            bool rightSelf = SelfIntersects(right);
            if (leftSelf || rightSelf || leftMiter || rightMiter)
            {
                offsetInvalid = true;
                if (leftMiter || rightMiter)
                    losses.Add(new E2pLoss(row.RowKey, "OFFSET_INVALID",
                        $"miter 한계 초과(한계 {req.MiterLimit.ToString("G4", CultureInfo.InvariantCulture)}, 급곡선 기준 {req.SharpTurnDeg.ToString("G4", CultureInfo.InvariantCulture)}°) — 배치 고정 금지"));
                if (leftSelf || rightSelf)
                    losses.Add(new E2pLoss(row.RowKey, "OFFSET_INVALID",
                        "오프셋 자기교차 — 배치 고정 금지"));
            }

            offsets.Add(new E2pOffset(row.RowKey, "LEFT", "ROW:" + row.RowKey + "/LEFT",
                Simplify(left), leftSelf, leftMiter, $"half_width={half.ToString("G9", CultureInfo.InvariantCulture)}"));
            offsets.Add(new E2pOffset(row.RowKey, "RIGHT", "ROW:" + row.RowKey + "/RIGHT",
                Simplify(right), rightSelf, rightMiter, $"half_width={half.ToString("G9", CultureInfo.InvariantCulture)}"));
        }

        bool placeable = !offsetInvalid && offsets.Count > 0;
        int created = placeable ? offsets.Count : 0;

        steps.Add($"Excel2PipeOutLine({req.Mode}) · '{req.WorkbookName}'[{req.SheetName}] rev {req.WorkbookRevision} · 행 {rows.Count} · 폭 의미 {req.WidthMeaning} · 배율 {f.ToString("G6", CultureInfo.InvariantCulture)}.");
        steps.Add("행별 원본 키 유지 · 단위 정규화 후 **순서 확정 중심선 분할** → 반폭 오프셋(좌/우) + join 후보 생성.");
        steps.Add($"폭 결손 정책 {req.MissingPolicy} · 개방 끝단 {req.CapPolicy} · 급곡선 기준 {req.SharpTurnDeg:G4}° · miter 한계 {req.MiterLimit:G4}.");
        steps.Add(placeable
            ? $"자기교차/miter 진단 통과 — 외곽·보조선 {created}건 생성 계획(신규/소유 객체만)."
            : "**자기교차/miter 진단 실패 — 배치 고정 금지**(생성 0건, 진단만 보고).");
        steps.Add("Excel 원본 보존 · 원본 행 유지 · 외경과 CAD 표시폭 분리 표기.");

        string commitState = placeable ? "NOT_APPLIED(create plan only)" : "REFUSED_BY_DIAGNOSTIC";

        var prov = new StringBuilder();
        prov.AppendLine("[C-012 Excel2PipeOutLine PROVENANCE]");
        prov.AppendLine("physical_od_distinct_from_cad_display_width=TRUE");
        prov.AppendLine("width_never_invented=TRUE");
        prov.AppendLine("sharp_turn_self_intersection_open_end_separate_policies=TRUE");
        prov.AppendLine("original_rows_preserved=TRUE");
        prov.AppendLine("missing_width_exclude_vs_fail_all_separated=TRUE");
        prov.AppendLine("physical_od_requires_explicit_intent_and_unit=TRUE");
        prov.AppendLine("no_placement_before_miter_and_self_intersection_check=TRUE");
        prov.AppendLine("write_scope=NEW_OWNED_OUTLINE_AND_AUXILIARY_OBJECTS_ONLY");
        prov.AppendLine("reuse=TECH-BIM-001|TECH-EXCEL-TABLE-SNAPSHOT-001|TECH-GEO-005|AL10-T09");

        var manifest = "[EXCEL2PIPEOUTLINE MANIFEST]\nmode=" + req.Mode +
            "\nworkbook=" + req.WorkbookName + "\nsheet=" + req.SheetName + "\nrev=" + req.WorkbookRevision +
            "\nwidth_meaning=" + req.WidthMeaning + "\nmissing_policy=" + req.MissingPolicy +
            "\ncap_policy=" + req.CapPolicy + "\nunit_factor=" + f.ToString("G6", CultureInfo.InvariantCulture) +
            "\nmiter_limit=" + req.MiterLimit.ToString("G4", CultureInfo.InvariantCulture) +
            "\nrows=" + rows.Count +
            "\noffsets=" + string.Join(";", offsets.Select(o => o.Lineage + ":" + o.Points.Count)) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.RowKey + ":" + l.Kind)) +
            "\ncreated=" + created +
            "\ncommit_state=" + commitState;

        var receipt = "[C-012 Excel2PipeOutLine RECEIPT]\noffsets_planned=" + offsets.Count +
            "\ncreated_objects=" + created +
            "\nexcel_modified=FALSE\nexcel_rows_deleted=0" +
            "\noriginal_rows_preserved=TRUE" +
            "\noffset_invalid=" + offsetInvalid +
            "\nwrite_scope=NEW_OWNED_OUTLINE_AND_AUXILIARY_OBJECTS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_OBJECTS_BY_RECEIPT";

        return new E2pResult(steps, errors, offsets, losses, created, true, true, true, true,
            true, offsetInvalid, commitState, manifest, prov.ToString(), receipt);
    }

    private static double? EffectiveWidth(E2pRow row, E2pWidthMeaning meaning) =>
        meaning == E2pWidthMeaning.PHYSICAL_OD ? row.PhysicalOd : row.DisplayWidth;

    private static List<E2pPoint> BuildOffset(string rowKey, List<E2pPoint> pts, double half, bool left,
        E2pRequest req, out bool miterExceeded, out bool sharpTurn)
    {
        miterExceeded = false;
        sharpTurn = false;
        var segs = new List<(E2pPoint A, E2pPoint B)>();
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = new E2pPoint(pts[i].X + NormalX(pts[i], pts[i + 1], left) * half,
                                 pts[i].Y + NormalY(pts[i], pts[i + 1], left) * half);
            var b = new E2pPoint(pts[i + 1].X + NormalX(pts[i], pts[i + 1], left) * half,
                                 pts[i + 1].Y + NormalY(pts[i], pts[i + 1], left) * half);
            segs.Add((a, b));
        }

        var result = new List<E2pPoint> { segs[0].A };
        for (int i = 0; i < segs.Count - 1; i++)
        {
            var s1 = segs[i];
            var s2 = segs[i + 1];
            double ang = AngleBetween(s1, s2);
            double ratio = ang > 1e-9 ? 1.0 / Math.Cos(ang * Math.PI / 360.0) : 1.0;
            bool isSharp = ang > 180.0 - req.SharpTurnDeg;
            if (isSharp) sharpTurn = true;
            if (isSharp && ratio > req.MiterLimit)
            {
                miterExceeded = true;
                result.Add(s1.B);
                result.Add(s2.A);
                continue;
            }
            var inter = LineIntersect(s1, s2);
            if (inter == null) { result.Add(s1.B); result.Add(s2.A); }
            else result.Add(inter);
        }
        result.Add(segs[segs.Count - 1].B);
        return result;
    }

    private static double NormalX(E2pPoint a, E2pPoint b, bool left)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len <= 0) return 0;
        double nx = -dy / len, ny = dx / len;
        return left ? nx : -nx;
    }

    private static double NormalY(E2pPoint a, E2pPoint b, bool left)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len <= 0) return 0;
        double nx = -dy / len, ny = dx / len;
        return left ? ny : -ny;
    }

    private static double AngleBetween((E2pPoint A, E2pPoint B) s1, (E2pPoint A, E2pPoint B) s2)
    {
        double ax = s1.B.X - s1.A.X, ay = s1.B.Y - s1.A.Y;
        double bx = s2.B.X - s2.A.X, by = s2.B.Y - s2.A.Y;
        double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
        if (la <= 0 || lb <= 0) return 180.0;
        double cos = (ax * bx + ay * by) / (la * lb);
        cos = Math.Max(-1.0, Math.Min(1.0, cos));
        return Math.Acos(cos) * 180.0 / Math.PI;
    }

    private static E2pPoint? LineIntersect((E2pPoint A, E2pPoint B) s1, (E2pPoint A, E2pPoint B) s2)
    {
        double x1 = s1.A.X, y1 = s1.A.Y, x2 = s1.B.X, y2 = s1.B.Y;
        double x3 = s2.A.X, y3 = s2.A.Y, x4 = s2.B.X, y4 = s2.B.Y;
        double den = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4);
        if (Math.Abs(den) < 1e-12) return null;
        double t = ((x1 - x3) * (y3 - y4) - (y1 - y3) * (x3 - x4)) / den;
        return new E2pPoint(x1 + t * (x2 - x1), y1 + t * (y2 - y1));
    }

    private static bool SelfIntersects(List<E2pPoint> poly)
    {
        if (poly.Count < 4) return false;
        for (int i = 0; i < poly.Count - 1; i++)
            for (int j = i + 2; j < poly.Count - 1; j++)
            {
                if (i == 0 && j == poly.Count - 2) continue;
                if (ProperCross(poly[i], poly[i + 1], poly[j], poly[j + 1])) return true;
            }
        return false;
    }

    private static bool ProperCross(E2pPoint a, E2pPoint b, E2pPoint c, E2pPoint d)
    {
        double d1 = Cross(a, b, c), d2 = Cross(a, b, d), d3 = Cross(c, d, a), d4 = Cross(c, d, b);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static double Cross(E2pPoint o, E2pPoint a, E2pPoint b) =>
        (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    private static IReadOnlyList<E2pPoint> Simplify(List<E2pPoint> pts) =>
        pts.Select(p => new E2pPoint(Math.Round(p.X, 9), Math.Round(p.Y, 9))).ToList();

    private static E2pResult Refused(List<string> steps, List<string> errors, List<E2pLoss> losses) =>
        new(steps, errors, new List<E2pOffset>(), losses, 0, true, true, true, true, true, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}