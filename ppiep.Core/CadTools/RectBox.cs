using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum RbxMode { UNSPECIFIED, TWO_D, SOLID }

public sealed record RbxRequest(
    string ExpectedRevision, string ActualRevision,
    OdrPoint Anchor, OdrPoint BasisU, OdrPoint BasisV,
    double Width, double Height, RbxMode Mode, double SolidDepth, string UnitText,
    double OrthogonalityTolerance);

public sealed record RbxResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<OdrPoint> Rectangle, IReadOnlyList<OdrPoint> SolidVertices,
    string Lineage, bool IsSolid, bool PreviewOnly, bool DefaultProposalRecorded,
    string Manifest, string Provenance, string Receipt);

public static class RectBoxEngine
{
    private static readonly HashSet<string> Units = new(StringComparer.OrdinalIgnoreCase) { "mm", "m", "cm" };

    public static RbxResult Run(RbxRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var rect = new List<OdrPoint>();
        var solid = new List<OdrPoint>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.UnitText) || !Units.Contains(req.UnitText.Trim()))
            errors.Add($"UNSUPPORTED_UNIT: 단위 '{req.UnitText}' 미지원(mm/m/cm만).");
        if (req.Mode == RbxMode.UNSPECIFIED)
            errors.Add("MODE_UNSET: 결과 모드(2D/SOLID) 미지정 — 2D는 제안일 뿐 자동 채택 금지.");
        if (req.Width <= 0 || double.IsNaN(req.Width) || req.Height <= 0 || double.IsNaN(req.Height))
            errors.Add("INVALID_DIMENSION: 가로/높이는 양수여야 함(0·음수·NaN 금지).");
        double nu = Norm(req.BasisU), nv = Norm(req.BasisV);
        if (nu <= 1e-12 || nv <= 1e-12)
            errors.Add("UNSUPPORTED: basis(u/v) 0벡터 — 사각형 방향 정의 불가.");
        else
        {
            double dot = Dot(req.BasisU, req.BasisV) / (nu * nv);
            if (Math.Abs(dot) > req.OrthogonalityTolerance)
                errors.Add($"UNSUPPORTED: basis가 직교하지 않음(cos={dot:F6} > 공차 {req.OrthogonalityTolerance:G3}) — 사각형 정의 불가(추정 보정 금지).");
        }
        if (req.Mode == RbxMode.SOLID && (req.SolidDepth <= 0 || double.IsNaN(req.SolidDepth)))
            errors.Add("UNSUPPORTED: SOLID 모드인데 depth 미지정/비양수 — solid depth 필수.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(mode·치수·basis·depth 확인).");
            return Refused(steps, errors, true);
        }

        var uHat = Scale(req.BasisU, 1.0 / nu);
        var vHat = Scale(req.BasisV, 1.0 / nv);
        var p0 = req.Anchor;
        var p1 = Add(p0, Scale(uHat, req.Width));
        var p2 = Add(p1, Scale(vHat, req.Height));
        var p3 = Add(p0, Scale(vHat, req.Height));
        rect.AddRange(new[] { p0, p1, p2, p3 });

        bool isSolid = req.Mode == RbxMode.SOLID;
        if (isSolid)
        {
            var n = Normalize(Cross(uHat, vHat));
            var delta = Scale(n, req.SolidDepth);
            foreach (var p in rect) solid.Add(p);
            foreach (var p in rect) solid.Add(Add(p, delta));
        }

        string lineage = "RECTBOX:" + Fmt(req.Anchor) + "/w=" + req.Width.ToString("G6", CultureInfo.InvariantCulture) +
            "/h=" + req.Height.ToString("G6", CultureInfo.InvariantCulture) + "/" + req.Mode +
            (isSolid ? "/d=" + req.SolidDepth.ToString("G6", CultureInfo.InvariantCulture) : "");

        steps.Add($"사각BOX생성(CREATE) · 모드 {req.Mode} · anchor {Fmt(req.Anchor)} · 가로 {req.Width:G6}{req.UnitText} · 높이 {req.Height:G6}{req.UnitText}.");
        steps.Add($"basis 정규화 u {Fmt(uHat)} · v {Fmt(vHat)} · 직교 공차 {req.OrthogonalityTolerance:G3} 통과.");
        steps.Add(isSolid
            ? $"solid 생성: 8정점 프리즘 · depth {req.SolidDepth:G6}{req.UnitText}(법선 방향)."
            : "2D 사각형만 생성(4정점) · solid 없음(미리보기 단계 포함).");
        steps.Add("2D는 제안 수준으로만 기록하고 자동 채택하지 않음 · lineage 기록 · 원본 보존.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-147 사각BOX생성 PROVENANCE]");
        prov.AppendLine("2d_is_proposal_not_default=TRUE");
        prov.AppendLine("solid_depth_mandatory=TRUE");
        prov.AppendLine("positive_dimensions_required=TRUE");
        prov.AppendLine("orthogonal_basis_required=TRUE");
        prov.AppendLine("new_geometry_only=TRUE");
        prov.AppendLine("reuse=TECH-GEO-002|TECH-HOST-001|TECH-RECTBOX-001|TECH-UNIT-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-147.md 로컬 미존재)");

        var manifest = "[RECTBOX MANIFEST]\nmode=" + req.Mode + "\nanchor=" + Fmt(req.Anchor) +
            "\nwidth=" + req.Width.ToString("G6", CultureInfo.InvariantCulture) +
            "\nheight=" + req.Height.ToString("G6", CultureInfo.InvariantCulture) +
            "\ndepth=" + req.SolidDepth.ToString("G6", CultureInfo.InvariantCulture) +
            "\nunit=" + req.UnitText + "\nrect_vertices=" + rect.Count + "\nsolid_vertices=" + solid.Count +
            "\nlineage=" + lineage;

        var receipt = "[G-147 사각BOX생성 RECEIPT]\nplanned_rectangles=1\nplanned_solids=" + (isSolid ? 1 : 0) +
            "\nwrite_scope=NEW_RECTANGLE_OR_EXPLICIT_SOLID_ONLY\nexisting_geometry_untouched=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_BY_RECEIPT_ONLY\ncommit_gate=POLICY_CONSENT_THEN_CREATE";

        return new RbxResult(steps, errors, rect, solid, lineage, isSolid, true, true,
            manifest, prov.ToString(), receipt);
    }

    private static RbxResult Refused(List<string> steps, List<string> errors, bool proposal) =>
        new(steps, errors, new List<OdrPoint>(), new List<OdrPoint>(), "", false, true, proposal,
            "", "result=REFUSED no_change=TRUE", "");

    private static OdrPoint Add(OdrPoint a, OdrPoint b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    private static OdrPoint Scale(OdrPoint a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    private static double Dot(OdrPoint a, OdrPoint b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static OdrPoint Cross(OdrPoint a, OdrPoint b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    private static double Norm(OdrPoint a) => Math.Sqrt(Dot(a, a));
    private static OdrPoint Normalize(OdrPoint a)
    {
        var n = Norm(a);
        return n <= 1e-12 ? new OdrPoint(0, 0, 0) : Scale(a, 1.0 / n);
    }
    private static string Fmt(OdrPoint a) =>
        "(" + a.X.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Y.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Z.ToString("F3", CultureInfo.InvariantCulture) + ")";
}