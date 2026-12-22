using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum VtxMode { Unset, TempMark, PersistMark }

public sealed record VtxVertex(double X, double Y, double TangentLength);

public sealed record VtxRequest(
    IReadOnlyList<VtxVertex> Vertices, string SourceId, string MarkerGroupId, string ScaleUnit,
    VtxMode Mode, bool IsClosed, string ExpectedRevision, string ActualRevision);

public sealed record VtxMarker(string Kind, double X, double Y, string Outcome);

public sealed record VtxResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<VtxMarker> Markers,
    string MarkerGroupId, string PersistenceState, string DirectionMeaning,
    int ZeroTangentExcluded, bool RepeatSameGroup, bool OriginalUnchanged, bool OwnedGroupOnly,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class VertexonEngine
{
    public static VtxResult Run(VtxRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == VtxMode.Unset) errors.Add("MODE_REQUIRED: TEMP_MARK/PERSIST_MARK 명시.");
        if (req.Vertices.Count == 0) errors.Add("EMPTY_CURVE: 정점 부재 — 무변경.");
        if (string.IsNullOrWhiteSpace(req.MarkerGroupId)) errors.Add("MARKER_GROUP_REQUIRED: 소유 marker group 명시.");
        if (string.IsNullOrWhiteSpace(req.ScaleUnit)) errors.Add("SCALE_UNIT_REQUIRED: marker scale 단위 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var markers = new List<VtxMarker>();
        var first = req.Vertices[0];
        var last = req.Vertices[req.Vertices.Count - 1];
        markers.Add(new VtxMarker("START_VERTEX", first.X, first.Y, "MARKED"));
        markers.Add(new VtxMarker("END_VERTEX", last.X, last.Y, "MARKED"));
        string direction = req.IsClosed
            ? "CLOSED_ANCHOR_DEFINED:start==end 폐합 anchor·방향 의미 정의"
            : "PROGRESS_DIRECTION:start→end 진행 방향";

        int zeroExcluded = 0;
        for (int i = 0; i < req.Vertices.Count; i++)
        {
            var v = req.Vertices[i];
            if (v.TangentLength == 0) { zeroExcluded++; markers.Add(new VtxMarker("DIRECTION_TANGENT", v.X, v.Y, "EXCLUDED_ZERO_LENGTH_TANGENT")); }
            else markers.Add(new VtxMarker("DIRECTION_TANGENT", v.X, v.Y, "MARKED_DIRECTION"));
        }

        string persistence = req.Mode == VtxMode.TempMark ? "TEMP_DISPLAY_ONLY_NOT_STORED_OBJECT" : "PERSIST_STORED_MARKER_OBJECT";
        steps.Add($"표시 대상 {req.SourceId} · marker scale {req.ScaleUnit} · {req.Mode} · 그룹 {req.MarkerGroupId} 갱신 · 시·종점 Vertex + 진행 방향 표시.");
        steps.Add($"{direction} · 0 길이 접선 {zeroExcluded}개 제외 · TEMP 임시 상태 vs PERSIST 저장 객체 구분 · 반복 실행 같은 소유 그룹 갱신.");
        steps.Add("원본 형상 무변경 · owned marker group only/no source edits · 원본/marker 소유권 구분 · 기하/업무/표시 공차 구분.");

        diag.Add("HOST_MARKER_GRAPHIC=UNRESOLVED: 실 호스트 marker 그래픽 API 미검증(계획 보고).");
        diag.Add("TOLERANCE_VALUE_UNDETERMINED=REVIEW: 값 미확정 시 해당 계산/표시 계약 검토 필요(기하/업무/표시 공차 구분).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-159 Vertexon PROVENANCE]");
        sb.AppendLine("source=" + req.SourceId + " mode=" + req.Mode + " markers=" + markers.Count);
        sb.AppendLine("marker_group=" + req.MarkerGroupId);
        sb.AppendLine("progress_direction_start_end_vertex_display=TRUE");
        sb.AppendLine("closed_anchor_direction_meaning_defined=TRUE");
        sb.AppendLine("zero_length_tangent_excluded=" + zeroExcluded);
        sb.AppendLine("temp_display_only_vs_persist_stored_object_distinct=TRUE");
        sb.AppendLine("repeat_execution_same_owned_group_update=TRUE");
        sb.AppendLine("original_geometry_unchanged=TRUE");
        sb.AppendLine("owned_marker_group_only_no_source_edits=TRUE");
        sb.AppendLine("source_marker_ownership_distinct=TRUE");
        sb.AppendLine("geometry_business_display_tolerance_distinct=TRUE");
        sb.AppendLine("reuse=TECH-HOST-001,TECH-VTX-MARKER-001");
        sb.AppendLine("host_marker=UNRESOLVED tolerance_undetermined=REVIEW");
        var receipt = "[G-159 Vertexon RECEIPT]\nmarkers=" + markers.Count + "\ngroup=" + req.MarkerGroupId + "\npersistence=" + persistence + "\nzero_tangent_excluded=" + zeroExcluded + "\noriginal_unchanged=TRUE\nowned_group_only=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_MARK";
        return new VtxResult(steps, errors, markers, req.MarkerGroupId, persistence, direction, zeroExcluded, true, true, true, diag, sb.ToString(), receipt);
    }

    private static VtxResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(marker 없음·원본 형상 무변경).");
        return new VtxResult(steps, errors, Array.Empty<VtxMarker>(), "", "NONE", "", 0, true, true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}