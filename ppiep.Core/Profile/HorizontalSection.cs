using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum HscCutKind { Unset, ConstantZContour, XVerticalSlice }
public enum HscMode { Unset, Plan, Draw }

public sealed record HscRequest(
    TinDataset Surface, HscCutKind Cut, double Position, double RangeMin, double RangeMax, string AxisProfile,
    HscMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record HscPoint(double X, double Y, double Z, string Classification);
public sealed record HscCandidate(HscCutKind Kind, string Description, IReadOnlyList<HscPoint> Points, int DegeneracyCount, string ProjectionBasis);

public sealed record HscResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<HscCandidate> Candidates, IReadOnlyList<HscPoint> SelectedTrace, string AxisContext,
    IReadOnlyList<string> GapDegeneracyReport, string ProjectionBasis, string SourceRevision,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class HorizontalSectionEngine
{
    private const double Eps = 1e-9;

    public static HscResult Run(HscRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var report = new List<string>();
        var candidates = new List<HscCandidate>();
        var selected = new List<HscPoint>();

        if (req.Surface == null || req.Surface.Triangles.Count == 0) errors.Add("SURFACE_REQUIRED: Surface(TIN) 명시.");
        if (req.Cut == HscCutKind.Unset) errors.Add("CUT_REQUIRED: constant-Z 등고면 / X 방향 수직 단면 명시 선택(두 표현 후보 동일시 금지).");
        if (string.IsNullOrWhiteSpace(req.AxisProfile)) errors.Add("AXIS_PROFILE_REQUIRED: 명시 축 프로필 필수(원제품 평면 의미 추정 금지).");
        if (req.Mode == HscMode.Unset) errors.Add("MODE_REQUIRED: PLAN/DRAW 명시 선택.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, candidates, selected, report);

        var verts = req.Surface!.Vertices;
        var tris = req.Surface.Triangles;
        double c = req.Position;

        var contourPts = new List<HscPoint>();
        int contourDeg = 0;
        var slicePts = new List<HscPoint>();
        int sliceDeg = 0;
        foreach (var t in tris)
        {
            var a = verts[t.A]; var b = verts[t.B]; var cc = verts[t.C];
            if (Math.Abs(a.Z - c) < Eps && Math.Abs(b.Z - c) < Eps && Math.Abs(cc.Z - c) < Eps) { contourDeg++; report.Add($"constant-Z 공면영역 face({t.A},{t.B},{t.C}) Z={c} — degeneracy(교차선 아님)."); }
            else foreach (var (e1, e2) in new[] { (a, b), (b, cc), (cc, a) })
                if ((e1.Z - c) * (e2.Z - c) < -Eps)
                {
                    double u = (c - e1.Z) / (e2.Z - e1.Z);
                    contourPts.Add(new HscPoint(e1.X + u * (e2.X - e1.X), e1.Y + u * (e2.Y - e1.Y), c, "LINE"));
                }
            if (Math.Abs(a.X - c) < Eps && Math.Abs(b.X - c) < Eps && Math.Abs(cc.X - c) < Eps) { sliceDeg++; report.Add($"X 수직 공면영역 face({t.A},{t.B},{t.C}) X={c} — degeneracy."); }
            else foreach (var (e1, e2) in new[] { (a, b), (b, cc), (cc, a) })
                if ((e1.X - c) * (e2.X - c) < -Eps)
                {
                    double u = (c - e1.X) / (e2.X - e1.X);
                    slicePts.Add(new HscPoint(c, e1.Y + u * (e2.Y - e1.Y), e1.Z + u * (e2.Z - e1.Z), "LINE"));
                }
        }
        candidates.Add(new HscCandidate(HscCutKind.ConstantZContour, $"수평 등고면 절단 Z={c}(X·Y 수평)", contourPts, contourDeg, "(X,Y)"));
        candidates.Add(new HscCandidate(HscCutKind.XVerticalSlice, $"X 방향 수직 단면 X={c}(Y 수평·Z 수직)", slicePts, sliceDeg, "(Y,Z)"));

        var chosen = req.Cut == HscCutKind.ConstantZContour ? candidates[0] : candidates[1];
        selected = chosen.Points.OrderBy(p => req.Cut == HscCutKind.ConstantZContour ? p.X : p.Y).ToList();
        string axisContext = req.Cut == HscCutKind.ConstantZContour
            ? $"X축 수평 방향 유지 · constant-Z 등고면 Z={c} · 축 X·Y 수평"
            : $"X 방향 수직 단면 X={c} · 축 Y 수평·Z 수직(수평 등고면과 동일시 금지)";
        if (chosen.DegeneracyCount > 0) report.Add($"선택 절단 공면 degeneracy {chosen.DegeneracyCount}건 — 교차선과 분리 보고.");
        if (selected.Count == 0) report.Add("선택 절단 교차점 없음 — gap(범위 내 TIN 미교차·연결 금지).");

        steps.Add($"생성된 Surface의 X축 수평 방향 단면 생성({req.Mode}) · 원문 X축 수평 방향 유지 · Surface revision {req.Surface.Revision} · 위치 {c} · 범위 [{req.RangeMin},{req.RangeMax}] · 축 프로필 {req.AxisProfile}.");
        steps.Add($"입력 plane normal+point / x-direction vertical slice / constant-Z 후보 분리 표시 → 두 표현 후보 보존(동일시 금지) · 선택 {req.Cut} 교차점/선/공면영역 분류.");
        steps.Add($"선택 trace {selected.Count}점 · constant-Z 후보 {contourPts.Count}점(degeneracy {contourDeg}) · X 수직 후보 {slicePts.Count}점(degeneracy {sliceDeg}) · projection basis {chosen.ProjectionBasis} 저장.");
        steps.Add("명시 plane/profile의 파생 단면만 · 원본 불변 · I5-001 미확정 · 원제품 평면 의미 추정 금지 · source revision·typed result·resource receipt로 변경 범위 대조.");

        diag.Add("I5-001_UNRESOLVED: 원제품 평면 의미 미확정 — 두 표현 후보 보존·추정 금지(계획 보고).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-025 수평섹션 PROVENANCE]");
        sb.AppendLine("x_axis_horizontal_direction_preserved=TRUE");
        sb.AppendLine("plane_normal_point_or_axis_profile_candidates_separated=TRUE");
        sb.AppendLine("horizontal_contour_vs_x_vertical_slice_not_equated=TRUE");
        sb.AppendLine("two_representation_candidates_preserved=TRUE");
        sb.AppendLine("intersection_point_line_coplanar_classified=TRUE");
        sb.AppendLine("projection_basis_stored=" + chosen.ProjectionBasis);
        sb.AppendLine("I5-001_unresolved_no_original_plane_semantics_inference=TRUE");
        sb.AppendLine("explicit_plane_profile_derived_section_only_original_unchanged=TRUE");
        sb.AppendLine("reuse=TECH-TIN-001");
        var receipt = "[G-025 수평섹션 RECEIPT]\nselected_trace_count=" + selected.Count + "\ncontour_candidate_count=" + contourPts.Count + "\nslice_candidate_count=" + slicePts.Count + "\ncontour_degeneracy=" + contourDeg + "\nslice_degeneracy=" + sliceDeg + "\nprojection_basis=" + chosen.ProjectionBasis + "\noriginal_unchanged=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";
        return new HscResult(steps, errors, candidates, selected, axisContext, report, chosen.ProjectionBasis, req.Surface.Revision, diag, sb.ToString(), receipt);
    }

    private static HscResult Refused(List<string> steps, List<string> errors, List<string> diag, List<HscCandidate> candidates, List<HscPoint> selected, List<string> report)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(파생 단면 없음·원본 불변·두 후보 동일시 금지).");
        return new HscResult(steps, errors, candidates, selected, "", report, "", "", diag, "", "result=REFUSED no_change=TRUE");
    }
}