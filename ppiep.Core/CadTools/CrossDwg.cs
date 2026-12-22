using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum XfCoordPolicy { KeepNumericWcs, KeepPhysical, Reproject }
public enum XfDefPolicy { ReuseIfEqual, Rename, Reject }
public enum XfDataPolicy { PreserveAll, ExplicitLoss }

public sealed record XfDefinition(string Name, string Kind, string SourceSignature, string? TargetSignature);

public sealed record XfEntity(
    string EntityId,
    string Revision,
    string Kind,
    IReadOnlyList<(double X, double Y, double Z)> Points,
    bool HasCurves,
    IReadOnlyList<string> XDataApps,
    int OdRecordCount,
    bool UnknownProxy,
    IReadOnlyList<string> HardRefs,
    IReadOnlyList<string> SoftRefs);

public sealed record XfReprojectOp(double Scale, double RotationDeg, double Tx, double Ty, bool Declared);

public sealed record XfRequest(
    string SourceDrawingId,
    string SourceRevision,
    string TargetDrawingId,
    string TargetRevision,
    IReadOnlyList<XfEntity> Entities,
    XfCoordPolicy CoordPolicy,
    string SourceUnits,
    string TargetUnits,
    double UnitFactor,
    bool FramesCompatibleDeclared,
    string SourceCrs,
    string TargetCrs,
    XfReprojectOp Reproject,
    bool CurveLossDeclared,
    IReadOnlyList<XfDefinition> Definitions,
    XfDefPolicy DefPolicy,
    XfDataPolicy DataPolicy);

public sealed record XfIdMap(string SourceId, string TargetId);
public sealed record XfDepMap(string SourceRef, string TargetRef, string Role);
public sealed record XfDefAction(string Name, string Kind, string Action, string Detail);

public sealed record XfResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<XfIdMap> IdMap,
    IReadOnlyList<XfDepMap> DependencyMap,
    IReadOnlyList<XfDefAction> DefinitionActions,
    IReadOnlyList<(string EntityId, IReadOnlyList<(double X, double Y, double Z)> Points)> StagedGeometry,
    string Provenance,
    string Receipt);

public static class CrossDwgEngine
{
    public static XfResult Run(XfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.SourceDrawingId) || string.IsNullOrWhiteSpace(req.TargetDrawingId))
            errors.Add("DRAWING_REQUIRED: 소스/대상 도면 명시 필수.");
        if (req.SourceDrawingId == req.TargetDrawingId)
            errors.Add("SAME_DRAWING: 소스와 대상이 동일 도면(전송 아님 — 거절).");
        if (string.IsNullOrWhiteSpace(req.SourceRevision) || string.IsNullOrWhiteSpace(req.TargetRevision))
            errors.Add("SOURCE_STALE: 소스/대상 revision 동결 필수.");
        if (req.Entities == null || req.Entities.Count == 0)
            errors.Add("SELECTION_REQUIRED: 소스 선택 1건 이상.");

        if (req.CoordPolicy == XfCoordPolicy.KeepPhysical)
        {
            if (string.IsNullOrWhiteSpace(req.SourceUnits) || string.IsNullOrWhiteSpace(req.TargetUnits))
                errors.Add("UNIT_UNKNOWN: 물리 모드는 양측 단위 선언 필수(자동변환 금지).");
            else if (req.UnitFactor <= 0 || double.IsNaN(req.UnitFactor) || double.IsInfinity(req.UnitFactor))
                errors.Add("UNIT_UNKNOWN: 단위 인자 양수 유한 명시 필수.");
            else if (!req.FramesCompatibleDeclared)
                errors.Add("FRAME_INCOMPATIBLE: 좌표계 호환 선언 없이는 물리 변환 금지.");
        }
        else if (req.CoordPolicy == XfCoordPolicy.Reproject)
        {
            if (string.IsNullOrWhiteSpace(req.SourceCrs) || string.IsNullOrWhiteSpace(req.TargetCrs))
                errors.Add("CRS_UNKNOWN: 재투영은 양측 CRS 선언 필수.");
            if (!req.Reproject.Declared)
                errors.Add("OPERATION_UNKNOWN: 재투영 연산 파라미터 명시 필수(미지 연산 금지).");
        }

        var defActions = new List<XfDefAction>();
        if (req.Definitions != null)
        {
            foreach (var d in req.Definitions)
            {
                if (d.TargetSignature == null)
                { defActions.Add(new XfDefAction(d.Name, d.Kind, "CREATE_NEW", "대상에 부재 — 신규 생성(대상 기존 정의 불변).")); continue; }
                if (d.TargetSignature == d.SourceSignature)
                { defActions.Add(new XfDefAction(d.Name, d.Kind, "REUSE_VERIFIED", "동일 서명 검증 재사용.")); continue; }
                switch (req.DefPolicy)
                {
                    case XfDefPolicy.ReuseIfEqual:
                        errors.Add($"DEFINITION_CONFLICT: '{d.Name}'({d.Kind}) 동일명 상이 정의 — REUSE_IF_EQUAL은 거절(무단 변경 금지).");
                        defActions.Add(new XfDefAction(d.Name, d.Kind, "CONFLICT", ""));
                        break;
                    case XfDefPolicy.Rename:
                        defActions.Add(new XfDefAction(d.Name, d.Kind, "RENAME_NEW", $"'{d.Name}_PT1' 신규(대상 원정의 불변)."));
                        break;
                    case XfDefPolicy.Reject:
                        errors.Add($"DEFINITION_CONFLICT: '{d.Name}'({d.Kind}) 상이 정의 — REJECT 정책 거절.");
                        defActions.Add(new XfDefAction(d.Name, d.Kind, "REJECTED", ""));
                        break;
                }
            }
        }

        var idMap = new List<XfIdMap>();
        var depMap = new List<XfDepMap>();
        var staged = new List<(string EntityId, IReadOnlyList<(double X, double Y, double Z)> Points)>();
        var losses = new List<string>();
        int seq = 1;
        if (req.Entities != null)
        {
            foreach (var e in req.Entities)
            {
                if (e.Revision != req.SourceRevision)
                { errors.Add($"SOURCE_STALE: 엔티티 {e.EntityId} revision 불일치."); continue; }
                if (e.Points == null || e.Points.Count == 0)
                { errors.Add($"GEOMETRY_MISSING: 엔티티 {e.EntityId} 좌표 결손."); continue; }
                if (e.UnknownProxy && req.DataPolicy == XfDataPolicy.PreserveAll)
                { errors.Add($"METADATA_LOSS: 엔티티 {e.EntityId} 미지 프록시 — PreserveAll은 보존 불가 시 전체 롤백(묵시 손실 금지)."); continue; }
                if (e.UnknownProxy) losses.Add($"{e.EntityId}:proxy_dropped");
                if (e.OdRecordCount > 0 && req.DataPolicy == XfDataPolicy.PreserveAll)
                { errors.Add($"METADATA_LOSS: 엔티티 {e.EntityId} OD {e.OdRecordCount}건 — PreserveAll 보존 호스트 미검증(전체 롤백·묵시 손실 금지)."); continue; }
                if (e.OdRecordCount > 0) losses.Add($"{e.EntityId}:od_{e.OdRecordCount}_records_explicit_loss");
                foreach (var app in e.XDataApps)
                    depMap.Add(new XfDepMap(app, "app:" + app, "XDATA_APP_REGISTER"));

                string newId = $"tgt-{seq++}";
                idMap.Add(new XfIdMap(e.EntityId, newId));
                foreach (var hr in e.HardRefs)
                {
                    var mapped = idMap.FirstOrDefault(m => m.SourceId == hr)?.TargetId;
                    if (mapped == null) { errors.Add($"DANGLING_REF: 엔티티 {e.EntityId} hard 참조 '{hr}' 매핑 부재(폐포 미완)."); continue; }
                    depMap.Add(new XfDepMap(hr, mapped, "HARD"));
                }
                foreach (var sr in e.SoftRefs)
                {
                    var mapped = idMap.FirstOrDefault(m => m.SourceId == sr)?.TargetId;
                    depMap.Add(new XfDepMap(sr, mapped ?? "soft:unresolved:" + sr, mapped == null ? "SOFT_UNRESOLVED" : "SOFT"));
                }

                var pts = e.Points.ToList();
                if (req.CoordPolicy == XfCoordPolicy.KeepPhysical)
                    pts = pts.Select(p => (p.X * req.UnitFactor, p.Y * req.UnitFactor, p.Z * req.UnitFactor)).ToList();
                else if (req.CoordPolicy == XfCoordPolicy.Reproject)
                {
                    if (e.HasCurves && !req.CurveLossDeclared)
                    { errors.Add($"CURVE_LOSS_DEFERRED: 엔티티 {e.EntityId} 곡선 재투영 손실 미선언(비선형 처리 보류 — 거절)."); continue; }
                    if (e.HasCurves) losses.Add($"{e.EntityId}:curve_linearized");
                    double th = req.Reproject.RotationDeg * Math.PI / 180.0;
                    double c = Math.Cos(th), s = Math.Sin(th);
                    pts = pts.Select(p => (
                        req.Reproject.Scale * (c * p.X - s * p.Y) + req.Reproject.Tx,
                        req.Reproject.Scale * (s * p.X + c * p.Y) + req.Reproject.Ty,
                        p.Z)).ToList();
                }
                staged.Add((e.EntityId, pts));
            }
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 스테이징 검증 실패 — 대상 무변경·소스 불변(전체 롤백).");
            var refusedPlan = defActions.Where(a => a.Action is "CONFLICT" or "REJECTED").ToList();
            return new XfResult(steps, errors, Array.Empty<XfIdMap>(), Array.Empty<XfDepMap>(), refusedPlan, Array.Empty<(string, IReadOnlyList<(double X, double Y, double Z)>)>(), "",
                "result=REFUSED target_untouched=TRUE source_unchanged=TRUE rollback=FULL");
        }

        steps.Add($"좌표 {req.CoordPolicy} · 정의 {req.DefPolicy} · 데이터 {req.DataPolicy} · 엔티티 {req.Entities!.Count}건 매핑.");
        steps.Add("스테이징 검증 통과(참조 폐포·기하·메타데이터) — 게시 전 대상 정의 불변·소스 불변·디스크 상태 분리.");

        return new XfResult(steps, errors, idMap, depMap, defActions, staged,
            BuildProvenance(req, idMap, losses), BuildReceipt(req, idMap, depMap, losses));
    }

    private static string BuildProvenance(XfRequest req, IReadOnlyList<XfIdMap> idMap, IReadOnlyList<string> losses)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-143 복사후붙여넣기 PROVENANCE]");
        sb.AppendLine($"source={req.SourceDrawingId}@{req.SourceRevision} target={req.TargetDrawingId}@{req.TargetRevision}");
        sb.AppendLine($"coord_policy={req.CoordPolicy} def_policy={req.DefPolicy} data_policy={req.DataPolicy}");
        sb.AppendLine($"units={req.SourceUnits}→{req.TargetUnits} factor={req.UnitFactor} frames_compatible_declared={req.FramesCompatibleDeclared}");
        sb.AppendLine($"crs={req.SourceCrs}→{req.TargetCrs} reproject_declared={req.Reproject.Declared} curve_loss_declared={req.CurveLossDeclared}");
        foreach (var m in idMap) sb.AppendLine($"id_map {m.SourceId} → {m.TargetId}");
        foreach (var l in losses) sb.AppendLine($"explicit_loss {l}");
        sb.AppendLine("source_unchanged=TRUE");
        sb.AppendLine("target_definitions_not_replaced_by_default=TRUE");
        sb.AppendLine("document_and_disk_states_separate=TRUE");
        sb.AppendLine("staged_validation_before_publish=TRUE");
        sb.AppendLine("unknown_commit=RECONCILE_RECEIPT_NO_BLIND_RETRY");
        return sb.ToString();
    }

    private static string BuildReceipt(XfRequest req, IReadOnlyList<XfIdMap> idMap, IReadOnlyList<XfDepMap> depMap, IReadOnlyList<string> losses)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-143 복사후붙여넣기 RECEIPT]");
        sb.AppendLine($"coord_policy={req.CoordPolicy}");
        sb.AppendLine($"id_map_count={idMap.Count}");
        sb.AppendLine($"dependency_map_count={depMap.Count}");
        sb.AppendLine($"definition_actions={req.Definitions?.Count ?? 0}");
        sb.AppendLine($"explicit_losses={losses.Count}");
        sb.AppendLine("source_unchanged=TRUE");
        sb.AppendLine("target_scope_only=TRUE");
        sb.AppendLine("unsaved_revision=HOST_REPORTED (미저장 revision 신뢰성 pending)");
        sb.AppendLine("commit_gate=STAGE_VALIDATE_PUBLISH_READBACK");
        return sb.ToString();
    }
}