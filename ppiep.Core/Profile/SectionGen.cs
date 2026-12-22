using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SgnMode { Unset, ExactPlane, CorridorSample, Draw }

public sealed record SgnSurveyVertex(double X, double Y, double Z);
public sealed record SgnSurveyObject(string Id, IReadOnlyList<SgnSurveyVertex> Vertices);
public sealed record SgnPathPoint(double X, double Y);

public sealed record SgnRequest(
    IReadOnlyList<SgnSurveyObject> Objects, IReadOnlyList<SgnPathPoint> Path, double PlaneZ, double CorridorTolerance,
    SgnMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record SgnSectionPoint(double Chainage, double Offset, double Z, string SourceObjectId, string Method);

public sealed record SgnResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SgnSectionPoint> ExactPlaneTrace, IReadOnlyList<SgnSectionPoint> CorridorSamples,
    IReadOnlyList<string> ObjectMapping, bool MultipleHeightsPreserved, bool NoAutoTin,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class SectionGenEngine
{
    private const double Eps = 1e-9;

    public static SgnResult Run(SgnRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var exact = new List<SgnSectionPoint>();
        var corridor = new List<SgnSectionPoint>();
        var mapping = new List<string>();

        if (req.Objects == null || req.Objects.Count == 0) errors.Add("OBJECTS_REQUIRED: 3D 측량도면 객체 명시(임의 TIN 재구성 금지).");
        if (req.Path == null || req.Path.Count < 2) errors.Add("PATH_REQUIRED: 절단 경로 명시.");
        if (req.Mode == SgnMode.Unset) errors.Add("MODE_REQUIRED: EXACT_PLANE/CORRIDOR_SAMPLE/DRAW 명시 선택(교차/투영 혼동 금지).");
        if (req.Mode == SgnMode.CorridorSample && req.CorridorTolerance <= 0) errors.Add("CORRIDOR_TOLERANCE_REQUIRED: 거리 허용 범위 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, exact, corridor, mapping);

        foreach (var obj in req.Objects!)
        {
            var vs = obj.Vertices;
            for (int i = 0; i + 1 < vs.Count; i++)
            {
                var a = vs[i]; var b = vs[i + 1];
                if ((a.Z - req.PlaneZ) * (b.Z - req.PlaneZ) < -Eps)
                {
                    double u = (req.PlaneZ - a.Z) / (b.Z - a.Z);
                    double px = a.X + u * (b.X - a.X), py = a.Y + u * (b.Y - a.Y);
                    var (ch, off) = ProjectToPath(px, py, req.Path!);
                    exact.Add(new SgnSectionPoint(ch, off, req.PlaneZ, obj.Id, "INTERSECTION"));
                    mapping.Add($"INTERSECTION {obj.Id} chainage={ch:F3} Z={req.PlaneZ:F3}(실제 교차).");
                }
            }
        }
        foreach (var obj in req.Objects)
        {
            foreach (var v in obj.Vertices)
            {
                var (ch, off) = ProjectToPath(v.X, v.Y, req.Path!);
                if (Math.Abs(off) <= req.CorridorTolerance + Eps)
                {
                    corridor.Add(new SgnSectionPoint(ch, off, v.Z, obj.Id, "PROJECTION_SAMPLE"));
                    mapping.Add($"PROJECTION_SAMPLE {obj.Id} chainage={ch:F3} offset={off:F3} Z={v.Z:F3}(표본 투영·교차 아님).");
                }
            }
        }
        exact = exact.OrderBy(p => p.Chainage).ToList();
        corridor = corridor.OrderBy(p => p.Chainage).ToList();
        bool multipleHeights = corridor.GroupBy(p => Math.Round(p.Chainage, 3)).Any(g => g.Select(p => p.Z).Distinct().Count() > 1)
            || exact.GroupBy(p => Math.Round(p.Chainage, 3)).Any(g => g.Select(p => p.Z).Distinct().Count() > 1);

        steps.Add($"3D 측량도면에서 단면도 생성({req.Mode}) · 객체 {req.Objects.Count}개 · 경로 {req.Path!.Count}점 · 평면 Z={req.PlaneZ} · corridor 허용 {req.CorridorTolerance}.");
        steps.Add($"EXACT_PLANE 실제 entity-plane intersection {exact.Count}점 · CORRIDOR_SAMPLE 거리 허용 표본 투영 {corridor.Count}점 — 분리(교차/투영 자료 혼동 금지)·표본/교차/표현 분리.");
        steps.Add($"거리·offset·Z provenance → 복수점 보존(복수 높이 {multipleHeights}) · 정렬·표현 · 표본/원본 객체 매핑 {mapping.Count}건.");
        steps.Add("3D 측량 객체 임의 TIN 재구성 금지 · TIN 자동생성 금지 · 원본 측량 객체 읽기 전용 · 선택 view만 적용 · source revision·typed result·resource receipt로 변경 범위 대조.");

        diag.Add("ORIGINAL_3D_EVALUATOR_UNRESOLVED: 원본 3D evaluator 실 호스트 API 미확정 — 계획 보고(실호출 검증 필요).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-027 단면생성 PROVENANCE]");
        sb.AppendLine("exact_plane_corridor_sample_separated=TRUE");
        sb.AppendLine("sample_intersection_representation_separated=TRUE");
        sb.AppendLine("survey_3d_object_no_arbitrary_tin_reconstruction=TRUE");
        sb.AppendLine("actual_intersection_vs_tolerance_corridor_projection_distinguished=TRUE");
        sb.AppendLine("multiple_heights_preserved=" + (multipleHeights ? "TRUE" : "SINGLE_HEIGHT_INPUT"));
        sb.AppendLine("auto_tin_prohibited=TRUE");
        sb.AppendLine("intersection_projection_data_not_confused=TRUE");
        sb.AppendLine("original_survey_object_readonly_selected_view_only=TRUE");
        sb.AppendLine("reuse=G027_SECTION_CONTRACT");
        var receipt = "[G-027 단면생성 RECEIPT]\nexact_plane_count=" + exact.Count + "\ncorridor_sample_count=" + corridor.Count + "\nobject_mapping_count=" + mapping.Count + "\nmultiple_heights=" + multipleHeights + "\nno_auto_tin=TRUE\noriginal_readonly=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";
        return new SgnResult(steps, errors, exact, corridor, mapping, multipleHeights, true, diag, sb.ToString(), receipt);
    }

    private static (double Chainage, double Offset) ProjectToPath(double x, double y, IReadOnlyList<SgnPathPoint> path)
    {
        double best = double.MaxValue, bestCh = 0, bestOff = 0, cum = 0;
        for (int i = 0; i + 1 < path.Count; i++)
        {
            var a = path[i]; var b = path[i + 1];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            double t = len < Eps ? 0 : ((x - a.X) * dx + (y - a.Y) * dy) / (len * len);
            t = Math.Max(0, Math.Min(1, t));
            double px = a.X + t * dx, py = a.Y + t * dy;
            double dist = Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
            if (dist < best)
            {
                best = dist; bestCh = cum + t * len;
                double cross = dx * (y - a.Y) - dy * (x - a.X);
                bestOff = len < Eps ? 0 : cross / len;
            }
            cum += len;
        }
        return (bestCh, bestOff);
    }

    private static SgnResult Refused(List<string> steps, List<string> errors, List<string> diag, List<SgnSectionPoint> exact, List<SgnSectionPoint> corridor, List<string> mapping)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(단면 없음·원본 읽기 전용·자동 TIN 금지·교차/투영 혼동 금지).");
        return new SgnResult(steps, errors, exact, corridor, mapping, false, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}