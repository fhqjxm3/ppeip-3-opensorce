using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PsmFlatPolicy { UNDEFINED_SKIP, UNDEFINED_REPORT }
public enum PsmDirectionSense { DOWNHILL, UPHILL, USER_DIRECTION }

public sealed record PsmTri(string FaceId, double X0, double Y0, double Z0,
    double X1, double Y1, double Z1, double X2, double Y2, double Z2);
public sealed record PsmSample(string SampleId, double X, double Y, double Z,
    double GradX, double GradY, double SlopeRatio, string DirectionState);
public sealed record PsmMark(string MarkId, string SampleId, double X0, double Y0, double X1, double Y1,
    double Length, double RequestedLength, bool Clipped, string DirectionState, string Provenance);
public sealed record PsmUndefined(string SampleId, double X, double Y, string Reason);
public sealed record PsmResidual(string Kind, string Target, string Detail);
public sealed record PsmLoss(string Target, string Kind, string Detail);

public sealed record PsmRequest(
    string SurfaceId, string ExpectedRevision, string ActualRevision, IReadOnlyList<PsmTri> Triangles,
    SlpRect? Roi, double SampleSpacing, PsmDirectionSense? Sense, double UserDirX, double UserDirY,
    PsmFlatPolicy? FlatPolicy, double FlatTolerance, double MarkLength, string StyleId,
    bool DrawConsented, double Epsilon);

public sealed record PsmResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<PsmSample> Samples,
    IReadOnlyList<PsmMark> Marks, IReadOnlyList<PsmUndefined> UndefinedDirections,
    IReadOnlyList<PsmResidual> Residuals, IReadOnlyList<PsmLoss> Losses,
    int SampleCount, int MarkCount, int ClippedCount, int OutsideDomain, int FlatCount,
    bool PlannedProvenanceOnly, bool FlatDirectionUndefined, bool NoCrossBoundaryMark,
    bool MarkingNotTerrainEdit, bool SurfaceUnmodified, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class PlannedSlopeMarkEngine
{
    public static PsmResult Run(PsmRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var samples = new List<PsmSample>();
        var marks = new List<PsmMark>();
        var undefined = new List<PsmUndefined>();
        var residuals = new List<PsmResidual>();
        var losses = new List<PsmLoss>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: planned surface revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.Roi == null || Math.Abs(req.Roi.X1 - req.Roi.X0) <= 1e-12 || Math.Abs(req.Roi.Y1 - req.Roi.Y0) <= 1e-12)
            errors.Add("ROI_UNRESOLVED: 분석 범위(ROI) 미확보 또는 면적 0.");
        if (!(req.SampleSpacing > 0)) errors.Add("SAMPLE_DENSITY_INVALID: 표기 밀도(샘플 간격)가 0 이하.");
        if (req.Sense == null) errors.Add("DIRECTION_SENSE_UNSPECIFIED: 방향 기준(downhill/uphill/user) 미명시.");
        if (req.FlatPolicy == null) errors.Add("FLAT_POLICY_UNSPECIFIED: 평탄면 정책 미명시.");
        if (!(req.MarkLength > 0)) errors.Add("MARK_LENGTH_INVALID: 표기 길이가 0 이하.");
        if (string.IsNullOrWhiteSpace(req.StyleId)) errors.Add("STYLE_UNSPECIFIED: 표기 스타일 미명시.");
        if (req.Triangles == null || req.Triangles.Count == 0) errors.Add("SURFACE_UNRESOLVED: 계획 지표면 삼각형 없음.");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        var roi = req.Roi!;
        var tris = req.Triangles!;

        steps.Add($"계획사면(Surface) · '{req.SurfaceId}' rev {req.ActualRevision} · 삼각형 {tris.Count} · ROI ({roi.X0:G6},{roi.Y0:G6})-({roi.X1:G6},{roi.Y1:G6}) · 샘플간격 {req.SampleSpacing:G6} · 방향 {req.Sense} · 평탄 정책 {req.FlatPolicy} · 표기길이 {req.MarkLength:G6} · style {req.StyleId}.");
        steps.Add("**planned surface 검증 → ROI 표본점 + 국소 경사 또는 사용자 방향** 산출(평탄면 방향은 undefined).");
        steps.Add("**표기 선분을 유효 domain으로 클립** — 지형 경계를 넘어 표기하지 않고 홀은 정책대로 처리.");

        double x0 = Math.Min(roi.X0, roi.X1), x1 = Math.Max(roi.X0, roi.X1);
        double y0 = Math.Min(roi.Y0, roi.Y1), y1 = Math.Max(roi.Y0, roi.Y1);
        int outside = 0, flat = 0, clipped = 0;
        for (double x = x0 + req.SampleSpacing / 2.0; x < x1 - 1e-9; x += req.SampleSpacing)
            for (double y = y0 + req.SampleSpacing / 2.0; y < y1 - 1e-9; y += req.SampleSpacing)
            {
                if (!TrySample(tris, x, y, req.SampleSpacing, eps, out double z, out double gx, out double gy))
                {
                    outside++;
                    continue;
                }
                double ratio = Math.Sqrt(gx * gx + gy * gy);
                string state = ratio <= req.FlatTolerance ? "UNDEFINED_FLAT" : "DEFINED";
                string sid = "S" + samples.Count.ToString(CultureInfo.InvariantCulture);
                samples.Add(new PsmSample(sid, Math.Round(x, 9), Math.Round(y, 9), Math.Round(z, 9),
                    Math.Round(gx, 9), Math.Round(gy, 9), Math.Round(ratio, 9), state));

                if (state == "UNDEFINED_FLAT")
                {
                    flat++;
                    if (req.FlatPolicy == PsmFlatPolicy.UNDEFINED_REPORT)
                        undefined.Add(new PsmUndefined(sid, Math.Round(x, 9), Math.Round(y, 9),
                            "평탄면 — 방향 undefined(방향을 만들어내지 않음)"));
                    continue;
                }

                double dx, dy;
                if (req.Sense == PsmDirectionSense.USER_DIRECTION)
                {
                    double ul = Math.Sqrt(req.UserDirX * req.UserDirX + req.UserDirY * req.UserDirY);
                    if (ul <= 1e-12)
                    {
                        undefined.Add(new PsmUndefined(sid, x, y, "사용자 방향 벡터가 0"));
                        continue;
                    }
                    dx = req.UserDirX / ul; dy = req.UserDirY / ul;
                }
                else
                {
                    double sign = req.Sense == PsmDirectionSense.DOWNHILL ? -1.0 : 1.0;
                    dx = sign * gx / ratio; dy = sign * gy / ratio;
                }

                double len = ClipToDomain(tris, x, y, dx, dy, req.MarkLength, roi, req.SampleSpacing / 40.0);
                if (len <= eps)
                {
                    undefined.Add(new PsmUndefined(sid, x, y, "유효 domain 밖 — 표기 생략"));
                    continue;
                }
                bool clip = len < req.MarkLength - 1e-9;
                if (clip) clipped++;
                marks.Add(new PsmMark("P" + marks.Count.ToString(CultureInfo.InvariantCulture), sid,
                    Math.Round(x, 9), Math.Round(y, 9),
                    Math.Round(x + dx * len, 9), Math.Round(y + dy * len, 9),
                    Math.Round(len, 9), req.MarkLength, clip,
                    req.Sense == PsmDirectionSense.USER_DIRECTION ? "USER_DIRECTION"
                        : req.Sense == PsmDirectionSense.DOWNHILL ? "DOWNHILL" : "UPHILL",
                    "PLANNED"));
            }

        residuals.Add(new PsmResidual("PLANNED_PROVENANCE", "SLOPEMARK",
            "계획 지표면 도출 표기 — 현황(status quo) provenance 없음(분리 기록)"));
        residuals.Add(new PsmResidual("FLAT_UNDEFINED", "SLOPEMARK",
            "평탄면(|grad|≤공차)은 방향 undefined — 임의 방향 생성 금지"));
        residuals.Add(new PsmResidual("BOUNDARY_CLIP", "SLOPEMARK",
            "표기 선분을 유효 domain으로 클립 — 지형 경계를 넘지 않음"));
        if (outside > 0)
            residuals.Add(new PsmResidual("NO_SURFACE_SAMPLES", "SLOPEMARK",
                $"삼각형이 없는 표본 {outside}건 — 표기 대상 아님"));

        losses.Add(new PsmLoss("TERRAIN", "NOT_TERRAIN_EDIT", "표기는 지형 편집이 아님 — 지표면 불변"));
        losses.Add(new PsmLoss("PROVENANCE", "STATUS_QUO_ABSENT", "현황/계획 provenance 분리 — 이 결과는 계획 전용"));
        losses.Add(new PsmLoss("EXPRESSION", "STYLE_RULE_UNRESOLVED",
            "실제 표현 규칙 미확정 — 스타일 ID만 기록"));

        steps.Add($"표본 {samples.Count} · 마크 {marks.Count}(클립 {clipped}) · 평탄 {flat} · 지형밖 {outside} · undefined 보고 {undefined.Count}.");
        steps.Add("**display group with planned provenance** — 지형은 변경하지 않는다.");

        string commitState = req.DrawConsented && marks.Count > 0
            ? "NOT_APPLIED(surface slope mark draw plan; host draw pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-046 계획사면(Surface) PROVENANCE]");
        prov.AppendLine("planned_vs_status_quo_provenance_separated=TRUE");
        prov.AppendLine("flat_surface_direction_undefined=TRUE");
        prov.AppendLine("no_mark_beyond_terrain_boundary=TRUE");
        prov.AppendLine("marking_is_not_terrain_edit=TRUE");
        prov.AppendLine("expression_rule_unresolved=TRUE");
        prov.AppendLine("surface_unmodified=TRUE");
        prov.AppendLine("write_scope=PLANNED_SLOPE_MARK_GROUP_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-TIN-001|A05-T02|A05-T08|TER-T03");

        var manifest = "[SURFACESLOPEMARK MANIFEST]\nsurface=" + req.SurfaceId + "@" + req.ActualRevision +
            "\nsamples=" + samples.Count + "\nmarks=" + marks.Count + "\nclipped=" + clipped +
            "\nflat=" + flat + "\noutside=" + outside +
            "\nsample_spacing=" + req.SampleSpacing.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmark_length=" + req.MarkLength.ToString("G9", CultureInfo.InvariantCulture) +
            "\nflat_tolerance=" + req.FlatTolerance.ToString("G9", CultureInfo.InvariantCulture) +
            "\ndirection_sense=" + req.Sense + "\nflat_policy=" + req.FlatPolicy +
            "\nstyle=" + req.StyleId + "\nprovenance=PLANNED" +
            "\ncommit_state=" + commitState;

        var receipt = "[G-046 계획사면(Surface) RECEIPT]\nsamples=" + samples.Count +
            "\nmarks=" + marks.Count + "\nclipped=" + clipped + "\nflat=" + flat +
            "\nsurface_modified=FALSE" +
            "\nwrite_scope=PLANNED_SLOPE_MARK_GROUP_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_PLANNED_MARK_GROUP_AND_REMOVE_BY_RECEIPT";

        return new PsmResult(steps, errors, samples, marks, undefined, residuals, losses,
            samples.Count, marks.Count, clipped, outside, flat, true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static bool TrySample(IReadOnlyList<PsmTri> tris, double x, double y, double h, double eps,
        out double z, out double gx, out double gy)
    {
        z = gx = gy = 0;
        if (!TryZ(tris, x, y, out z)) return false;
        if (!TryZ(tris, x + h / 2.0, y, out double xr) || !TryZ(tris, x - h / 2.0, y, out double xl)
            || !TryZ(tris, x, y + h / 2.0, out double yu) || !TryZ(tris, x, y - h / 2.0, out double yd))
        {
            gx = TryZ(tris, x + h / 2.0, y, out xr) ? (xr - z) / (h / 2.0)
                : TryZ(tris, x - h / 2.0, y, out xl) ? (z - xl) / (h / 2.0) : 0;
            gy = TryZ(tris, x, y + h / 2.0, out yu) ? (yu - z) / (h / 2.0)
                : TryZ(tris, x, y - h / 2.0, out yd) ? (z - yd) / (h / 2.0) : 0;
            return true;
        }
        gx = (xr - xl) / h;
        gy = (yu - yd) / h;
        return true;
    }

    private static bool TryZ(IReadOnlyList<PsmTri> tris, double x, double y, out double z)
    {
        z = 0;
        foreach (var t in tris)
        {
            double d = (t.X1 - t.X0) * (t.Y2 - t.Y0) - (t.X2 - t.X0) * (t.Y1 - t.Y0);
            if (Math.Abs(d) <= 1e-15) continue;
            double w0 = ((t.Y1 - t.Y2) * (x - t.X2) + (t.X2 - t.X1) * (y - t.Y2)) / d;
            double w1 = ((t.Y2 - t.Y0) * (x - t.X2) + (t.X0 - t.X2) * (y - t.Y2)) / d;
            double w2 = 1 - w0 - w1;
            if (w0 >= -1e-9 && w1 >= -1e-9 && w2 >= -1e-9)
            {
                z = w0 * t.Z0 + w1 * t.Z1 + w2 * t.Z2;
                return true;
            }
        }
        return false;
    }

    private static double ClipToDomain(IReadOnlyList<PsmTri> tris, double px, double py,
        double dx, double dy, double maxLen, SlpRect roi, double step)
    {
        double x0 = Math.Min(roi.X0, roi.X1), x1 = Math.Max(roi.X0, roi.X1);
        double y0 = Math.Min(roi.Y0, roi.Y1), y1 = Math.Max(roi.Y0, roi.Y1);
        double len = 0;
        for (double s = 0; s <= maxLen + 1e-12; s += step)
        {
            double x = px + dx * s, y = py + dy * s;
            bool inRoi = x >= x0 - 1e-9 && x <= x1 + 1e-9 && y >= y0 - 1e-9 && y <= y1 + 1e-9;
            if (!inRoi || !TryZ(tris, x, y, out _)) break;
            len = s;
            if (s + step > maxLen) { len = maxLen; break; }
        }
        return Math.Min(len, maxLen);
    }

    private static PsmResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<PsmSample>(), new List<PsmMark>(),
            new List<PsmUndefined>(), new List<PsmResidual>(), new List<PsmLoss>(),
            0, 0, 0, 0, 0, true, true, true, true, true, "REFUSED", "",
            "result=REFUSED no_change=TRUE", "");
}