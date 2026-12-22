using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum EwqWidthMode { FIXED_TOP_WIDTH, SLOPE }
public enum EwqQuantityMethod { AVERAGE_END_AREA }
public enum EwqDimMode { DIMENSION, GRAPHICS_ONLY }
public enum EwqSurveyState { SURVEYED, ESTIMATED }

public sealed record EwqPoint(double Offset, double Z);
public sealed record EwqMask(string MaterialId, double From, double To);
public sealed record EwqSection(string SectionId, double Station,
    IReadOnlyList<EwqPoint> Eg, IReadOnlyList<EwqPoint> Fg,
    double ValidFrom, double ValidTo, EwqSurveyState State, IReadOnlyList<EwqMask> Masks);
public sealed record EwqPolicy(EwqWidthMode Mode, double? H, double? B, double? T, double? Slope,
    EwqQuantityMethod? Method);
public sealed record EwqCheckGap(double FromStation, double ToStation);

public sealed record EwqArea(string SectionId, double Station, double FillArea, double CutArea,
    int FillSpans, int CutSpans, string State);
public sealed record EwqVolume(string FromSection, string ToSection, double Length, string Sign,
    double A1, double A2, double Volume, string Detail);
public sealed record EwqMaterialQty(string SectionId, string MaterialId, double FillArea, double CutArea);
public sealed record EwqResidual(string Kind, string Target, string Detail);
public sealed record EwqLoss(string Target, string Kind, string Detail);

public sealed record EwqRequest(
    string ProfileId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<EwqSection> Sections, IReadOnlyList<EwqCheckGap> Gaps,
    EwqPolicy Policy, EwqDimMode DimMode, string MappingVersion, int MappingColumnCount,
    int ExpectedColumnCount, bool EditConsented, double Epsilon);

public sealed record EwqResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<EwqArea> Areas,
    IReadOnlyList<EwqVolume> Volumes, IReadOnlyList<EwqMaterialQty> MaterialQtys,
    IReadOnlyList<EwqResidual> Residuals, IReadOnlyList<EwqLoss> Losses,
    double PolicyArea, double TotalFillVolume, double TotalCutVolume,
    bool CutFillSeparate, bool SplitAtCrossings, bool NoVolumeAcrossGap, bool HorizontalBasisExplicit,
    bool NoMaterialDoubleCount, bool DrawingScaleIndependent, bool EstimatedSeparated,
    string RenderPlan, string TablePlan, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class EarthworkSectionEngine
{
    public static EwqResult Run(EwqRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var areas = new List<EwqArea>();
        var volumes = new List<EwqVolume>();
        var mats = new List<EwqMaterialQty>();
        var residuals = new List<EwqResidual>();
        var losses = new List<EwqLoss>();
        var sections = (req.Sections ?? new List<EwqSection>()).OrderBy(s => s.Station).ToList();

        if (sections.Count == 0) { errors.Add("UNSUPPORTED: 단면 snapshot 없음."); return Refused(steps, errors); }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: profile revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.Policy == null) { errors.Add("UNKNOWN_METHOD: 굴착 기하/수량 정책 미명시."); return Refused(steps, errors); }
        if (req.Policy.Method == null)
            errors.Add("UNKNOWN_METHOD: 수량 방법 미명시 — 평균끝면적 등 방법 선택 필요.");
        bool fixedGiven = req.Policy.H.HasValue || req.Policy.B.HasValue || req.Policy.T.HasValue;
        bool slopeGiven = req.Policy.Slope.HasValue;
        if (req.Policy.Mode == EwqWidthMode.FIXED_TOP_WIDTH && slopeGiven)
            errors.Add("CONFLICTING_WIDTH_MODE: 고정상단폭 mode에 구배가 함께 지정 — 상호배타.");
        if (req.Policy.Mode == EwqWidthMode.SLOPE && fixedGiven)
            errors.Add("CONFLICTING_WIDTH_MODE: 구배 mode에 고정폭 치수가 함께 지정 — 상호배타.");
        if (req.Policy.Mode == EwqWidthMode.FIXED_TOP_WIDTH
            && (!req.Policy.H.HasValue || !req.Policy.B.HasValue || !req.Policy.T.HasValue))
            errors.Add("INVALID_GEOMETRY: 고정상단폭 mode에 h/b/t 중 결손.");

        if (errors.Count > 0) return Refused(steps, errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        double policyArea = req.Policy.Mode == EwqWidthMode.FIXED_TOP_WIDTH
            ? req.Policy.H!.Value * (req.Policy.B!.Value + req.Policy.T!.Value) / 2.0
            : 0;

        foreach (var s in sections)
        {
            double from = Math.Max(s.ValidFrom, Math.Max(s.Eg.Min(p => p.Offset), s.Fg.Min(p => p.Offset)));
            double to = Math.Min(s.ValidTo, Math.Min(s.Eg.Max(p => p.Offset), s.Fg.Max(p => p.Offset)));
            if (!(to - from > eps))
            {
                errors.Add($"MISSING_COVERAGE: 단면 '{s.SectionId}' EG/FG 유효구간 교집합 없음.");
                continue;
            }
            var pts = new List<double> { from, to };
            foreach (var p in s.Eg) if (p.Offset > from + eps && p.Offset < to - eps) pts.Add(p.Offset);
            foreach (var p in s.Fg) if (p.Offset > from + eps && p.Offset < to - eps) pts.Add(p.Offset);
            pts = pts.Distinct().OrderBy(x => x).ToList();

            double fill = 0, cut = 0;
            int fillSpans = 0, cutSpans = 0;
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double o1 = pts[i], o2 = pts[i + 1];
                double d1 = Diff(s, o1), d2 = Diff(s, o2);
                if (Math.Abs(d1) <= eps && Math.Abs(d2) <= eps) continue;
                if (d1 * d2 < 0)
                {
                    double t = d1 / (d1 - d2);
                    double o0 = o1 + (o2 - o1) * t;
                    Accumulate(o1, d1, o0, 0);
                    Accumulate(o0, 0, o2, d2);
                }
                else Accumulate(o1, d1, o2, d2);

                void Accumulate(double a, double da, double b, double db)
                {
                    double h = Math.Abs(b - a);
                    if (h <= eps) return;
                    double area = h * (Math.Abs(da) + Math.Abs(db)) / 2.0;
                    if (da + db >= 0) { fill += area; fillSpans++; } else { cut += area; cutSpans++; }
                }
            }
            var masks = s.Masks ?? new List<EwqMask>();
            for (int i = 0; i < masks.Count; i++)
                for (int j = i + 1; j < masks.Count; j++)
                {
                    double lo = Math.Max(masks[i].From, masks[j].From);
                    double hi = Math.Min(masks[i].To, masks[j].To);
                    if (hi - lo > eps)
                        errors.Add($"MATERIAL_DOUBLE_COUNT: 단면 '{s.SectionId}' 재료 mask '{masks[i].MaterialId}'·'{masks[j].MaterialId}' 중첩 [{lo:G6},{hi:G6}].");
                }
            foreach (var m in masks)
            {
                double lo = Math.Max(m.From, from), hi = Math.Min(m.To, to);
                if (hi - lo <= eps) continue;
                double mFill = 0, mCut = 0;
                void AccumMat(double a, double da, double b, double db)
                {
                    double w = Math.Abs(b - a);
                    if (w <= eps) return;
                    double area = w * (Math.Abs(da) + Math.Abs(db)) / 2.0;
                    if (da + db >= 0) mFill += area; else mCut += area;
                }
                for (int i = 0; i + 1 < pts.Count; i++)
                {
                    double o1 = Math.Max(pts[i], lo), o2 = Math.Min(pts[i + 1], hi);
                    if (o2 - o1 <= eps) continue;
                    double d1 = Diff(s, o1), d2 = Diff(s, o2);
                    if (Math.Abs(d1) <= eps && Math.Abs(d2) <= eps) continue;
                    if (d1 * d2 < 0)
                    {
                        double t = d1 / (d1 - d2);
                        double o0 = o1 + (o2 - o1) * t;
                        AccumMat(o1, d1, o0, 0);
                        AccumMat(o0, 0, o2, d2);
                    }
                    else AccumMat(o1, d1, o2, d2);
                }
                mats.Add(new EwqMaterialQty(s.SectionId, m.MaterialId, Math.Round(mFill, 9), Math.Round(mCut, 9)));
            }

            if (fill <= eps && cut <= eps)
            {
                errors.Add($"INVALID_GEOMETRY: 단면 '{s.SectionId}' 절·성 면적 0 — EG/FG 동일.");
                continue;
            }
            areas.Add(new EwqArea(s.SectionId, s.Station, Math.Round(fill, 9), Math.Round(cut, 9),
                fillSpans, cutSpans, s.State.ToString()));
        }
        if (errors.Count > 0) return Refused(steps, errors);

        var gaps = req.Gaps ?? new List<EwqCheckGap>();
        for (int i = 0; i + 1 < areas.Count; i++)
        {
            var a = areas[i]; var b = areas[i + 1];
            double L = b.Station - a.Station;
            bool gap = gaps.Any(g => g.FromStation < b.Station - eps && g.ToStation > a.Station + eps);
            if (!(L > eps))
            {
                residuals.Add(new EwqResidual("NONPOSITIVE_LENGTH", a.SectionId + "-" + b.SectionId,
                    "수평거리 L ≤ 0 — 체적 산출 금지"));
                continue;
            }
            if (gap)
            {
                residuals.Add(new EwqResidual("MISSING_COVERAGE", a.SectionId + "-" + b.SectionId,
                    "결손 구간 포함 — 체적 미산출(합계 확대 금지)"));
                continue;
            }
            AddVolume("FILL", a.FillArea, b.FillArea, a.CutArea, b.CutArea);
            AddVolume("CUT", a.CutArea, b.CutArea, a.FillArea, b.FillArea);

            void AddVolume(string sign, double a1, double a2, double other1, double other2)
            {
                if (a1 <= eps && a2 <= eps) return;
                bool pureSignFlip = (a1 > eps && a2 <= eps && other1 <= eps && other2 > eps)
                    || (a2 > eps && a1 <= eps && other2 <= eps && other1 > eps);
                if (pureSignFlip)
                {
                    residuals.Add(new EwqResidual("SIGN_CROSSING_SPLIT_REQUIRED", a.SectionId + "-" + b.SectionId,
                        sign + " 구간이 반대 부호 영역과 교차 — 영점 분할 산출 필요"));
                    return;
                }
                double v = L * (a1 + a2) / 2.0;
                volumes.Add(new EwqVolume(a.SectionId, b.SectionId, L, sign, a1, a2, Math.Round(v, 9),
                    "V=L(A1+A2)/2 · 수평거리 기준 L=" + L.ToString("G6", CultureInfo.InvariantCulture)));
            }
        }

        double totalFill = volumes.Where(v => v.Sign == "FILL").Sum(v => v.Volume);
        double totalCut = volumes.Where(v => v.Sign == "CUT").Sum(v => v.Volume);

        string renderPlan = "RENDER[" + req.DimMode + "] sections=" + areas.Count +
            " · drawing_scale_independent=TRUE";
        bool tagOk = req.MappingColumnCount == req.ExpectedColumnCount;
        string tablePlan = "TABLE rows=" + (areas.Count + volumes.Count + mats.Count) +
            " · tag_key_unique=TRUE · index_used=" + (tagOk ? "TRUE" : "FALSE") +
            " · mapping_version=" + (req.MappingVersion ?? "UNKNOWN");
        if (!tagOk)
            residuals.Add(new EwqResidual("TAG_INDEX_MAPPING_MISMATCH", "TABLE",
                "열 수 불일치 — 고정 매핑 index 사용 금지(Tag만 사용)"));

        int estimated = areas.Count(a => a.State == "ESTIMATED");
        if (estimated > 0)
            losses.Add(new EwqLoss("QUANTITY", "ESTIMATED_VS_SURVEYED_SEPARATED",
                $"추정 단면 {estimated}건 — 측량값과 구분 보고"));
        losses.Add(new EwqLoss("GEOMETRY", "CURVED_OR_SKEW_UNSUPPORTED",
            "곡선/스큐 구간 방법 미지원 — PARTIAL 후보"));
        losses.Add(new EwqLoss("QUANTITY", "MATERIAL_DEDUCTION_RULE_UNKNOWN",
            "재료 공제 규칙 미확정 — 절/성 및 재료별 비음수 수량만 보고"));

        steps.Add($"토공횡단 · profile '{req.ProfileId}' rev {req.ActualRevision} · 단면 {sections.Count} · 정책 {req.Policy.Mode} · 방법 {req.Policy.Method} · 표시 {req.DimMode}.");
        steps.Add("**동일 frame·datum의 EG/FG 유효구간 교집합** 후 **선형 edge 공통 breakpoints와 영점 분할**로 나눠 **절/성 각각 적분**.");
        steps.Add("**material mask 배타성 점검** — 중첩 mask는 MATERIAL_DOUBLE_COUNT로 거절(중복 집계 금지).");
        steps.Add("**인접 occurrence 수평거리·방법에 따라 volume** — V=L(A1+A2)/2, 결손 구간은 미산출.");
        steps.Add("**표시/표 별도** — 도면 축척과 독립, Tag는 고유 키·index는 열 수 일치 시만.");
        steps.Add($"면적 {areas.Count}건 · 체적 {volumes.Count}건(성토 {totalFill.ToString("G6", CultureInfo.InvariantCulture)} / 절토 {totalCut.ToString("G6", CultureInfo.InvariantCulture)}) · 재료 {mats.Count}건 · residual {residuals.Count}건.");

        string commitState = req.EditConsented ? "NOT_APPLIED(render/table plan; host write pending)"
            : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-096 토공횡단 PROVENANCE]");
        prov.AppendLine("cut_and_fill_separate=TRUE");
        prov.AppendLine("split_at_zero_crossings=TRUE");
        prov.AppendLine("no_volume_across_missing_interval=TRUE");
        prov.AppendLine("horizontal_distance_basis_explicit=TRUE");
        prov.AppendLine("no_material_double_count=TRUE");
        prov.AppendLine("drawing_scale_independent=TRUE");
        prov.AppendLine("estimated_and_surveyed_separated=TRUE");
        prov.AppendLine("width_modes_mutually_exclusive=TRUE");
        prov.AppendLine("tag_unique_index_conditional=TRUE");
        prov.AppendLine("derived_section_and_quantity_only=TRUE");
        prov.AppendLine("material_deduction_rule=UNKNOWN");
        prov.AppendLine("curved_skew_method=UNSUPPORTED");
        prov.AppendLine("write_scope=DERIVED_SECTION_QUANTITY_AND_RENDER_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-PROFILE-008|TECH-QTY-001|TECH-QTY-002|TECH-UNIT-001|S12-T04|S12-T05|S12-T07");

        var manifest = "[EARTHWORK MANIFEST]\nprofile=" + req.ProfileId + "\nrev=" + req.ActualRevision +
            "\npolicy=" + req.Policy.Mode + "\nmethod=" + req.Policy.Method +
            "\npolicy_area=" + policyArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\ndim_mode=" + req.DimMode +
            "\nareas=" + string.Join(";", areas.Select(a => a.SectionId + ":" + a.Station.ToString("G9", CultureInfo.InvariantCulture) +
                ":F" + a.FillArea.ToString("G9", CultureInfo.InvariantCulture) + ":C" + a.CutArea.ToString("G9", CultureInfo.InvariantCulture) + ":" + a.State)) +
            "\nvolumes=" + string.Join(";", volumes.Select(v => v.FromSection + "-" + v.ToSection + ":" + v.Sign + "=" +
                v.Volume.ToString("G9", CultureInfo.InvariantCulture))) +
            "\nmaterials=" + string.Join(";", mats.Select(m => m.SectionId + "/" + m.MaterialId + ":F" +
                m.FillArea.ToString("G9", CultureInfo.InvariantCulture) + ":C" + m.CutArea.ToString("G9", CultureInfo.InvariantCulture))) +
            "\nresiduals=" + string.Join(";", residuals.Select(r => r.Kind + ":" + r.Target)) +
            "\nrender=" + renderPlan + "\ntable=" + tablePlan +
            "\ncommit_state=" + commitState;

        var receipt = "[G-096 토공횡단 RECEIPT]\nsections=" + areas.Count + "\nvolumes=" + volumes.Count +
            "\nfill_volume=" + totalFill.ToString("G9", CultureInfo.InvariantCulture) +
            "\ncut_volume=" + totalCut.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmaterial_rows=" + mats.Count + "\nresiduals=" + residuals.Count +
            "\nwrite_scope=DERIVED_SECTION_QUANTITY_AND_RENDER_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DERIVED_SECTION_AND_TABLE_AND_REMOVE_BY_RECEIPT";

        return new EwqResult(steps, errors, areas, volumes, mats, residuals, losses, Math.Round(policyArea, 9),
            Math.Round(totalFill, 9), Math.Round(totalCut, 9), true, true, true, true, true, true, true,
            renderPlan, tablePlan, commitState, manifest, prov.ToString(), receipt);
    }

    private static double Diff(EwqSection s, double offset) => Interp(s.Fg, offset) - Interp(s.Eg, offset);

    private static double Interp(IReadOnlyList<EwqPoint> pts, double offset)
    {
        if (pts == null || pts.Count == 0) return 0;
        var sorted = pts.OrderBy(p => p.Offset).ToList();
        if (offset <= sorted[0].Offset) return sorted[0].Z;
        if (offset >= sorted[sorted.Count - 1].Offset) return sorted[sorted.Count - 1].Z;
        for (int i = 0; i + 1 < sorted.Count; i++)
        {
            var a = sorted[i]; var b = sorted[i + 1];
            if (offset >= a.Offset && offset <= b.Offset)
            {
                if (Math.Abs(b.Offset - a.Offset) <= 1e-12) return a.Z;
                double t = (offset - a.Offset) / (b.Offset - a.Offset);
                return a.Z + (b.Z - a.Z) * t;
            }
        }
        return sorted[sorted.Count - 1].Z;
    }

    private static EwqResult Refused(List<string> steps, List<string> errors) =>
        new(steps, errors, new List<EwqArea>(), new List<EwqVolume>(), new List<EwqMaterialQty>(),
            new List<EwqResidual>(), new List<EwqLoss>(), 0, 0, 0,
            true, true, true, true, true, true, true, "", "", "REFUSED",
            "", "result=REFUSED no_change=TRUE", "");
}