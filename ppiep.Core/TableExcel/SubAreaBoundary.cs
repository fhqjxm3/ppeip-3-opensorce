using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SabRingRole { OUTER, HOLE }

public sealed record SabVertex(double X, double Y);
public sealed record SabRing(SabRingRole Role, IReadOnlyList<SabVertex> Vertices, bool DeclaredClosed);
public sealed record SabField(int Code, string Name);
public sealed record SabSchema(string AppId, SabField AreaField, SabField CatchmentField, SabField UnitField);
public sealed record SabAreaUnit(string Name, double SquareMetersPerUnit);
public sealed record SabEntry(string AppId, int Code, string Value);

public sealed record SabRequest(
    string ExpectedRevision, string ActualRevision, string CatchmentId, string Crs,
    SabAreaUnit AreaUnit, double GeometryScale, double? ScaleTolerance,
    IReadOnlyList<SabRing> Rings, IReadOnlyList<SabRing> OtherCatchmentRings,
    SabSchema Schema, IReadOnlyList<SabEntry> ExistingEntries);

public sealed record SabWrite(string AppId, int Code, string Name, string OldValue, string NewValue);
public sealed record SabDiagnostic(string Code, string Reference, string Detail);

public sealed record SabResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<SabDiagnostic> Diagnostics,
    double AreaSourceUnits, double AreaDeclaredUnit, string UnitName, IReadOnlyList<SabWrite> Writes,
    int PreservedEntryCount, bool ScaleAppliedOnce, bool UnitConvertedOnce, bool HolesExcluded, bool OtherXDataPreserved,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class SubAreaBoundaryEngine
{
    public static SabResult Run(SabRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diagnostics = new List<SabDiagnostic>();
        var writes = new List<SabWrite>();

        var rings = req.Rings ?? new List<SabRing>();
        var others = req.OtherCatchmentRings ?? new List<SabRing>();
        var schemaIn = req.Schema;
        var schema = schemaIn ?? new SabSchema("", new SabField(-1, ""), new SabField(-1, ""), new SabField(-1, ""));
        var unitIn = req.AreaUnit;
        var unit = unitIn ?? new SabAreaUnit("", 0);

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_GEOMETRY: boundary revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.CatchmentId)) errors.Add("UNSUPPORTED: catchment ID 없음.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("UNKNOWN_AREA_UNIT: CRS 미선언 — 면적 산정 근거 불명.");
        if (unitIn == null || string.IsNullOrWhiteSpace(unit.Name) || unit.SquareMetersPerUnit <= 0)
            errors.Add("UNKNOWN_AREA_UNIT: 면적 단위/환산계수 미선언 — 단위 변환 금지.");
        if (req.GeometryScale <= 0 || double.IsNaN(req.GeometryScale) || double.IsInfinity(req.GeometryScale))
            errors.Add("UNSUPPORTED: geometry scale 양수 아님 — 변환 1회 규칙 적용 불가.");
        if (schemaIn == null || string.IsNullOrWhiteSpace(schema.AppId)
            || schema.AreaField.Code < 0 || schema.CatchmentField.Code < 0 || schema.UnitField.Code < 0)
            errors.Add("UNKNOWN_SCHEMA: app-scoped area/catchment/unit field code 미확정 — 레이아웃 가정 금지.");
        if (rings.Count == 0) errors.Add("UNSUPPORTED: 경계 ring 없음.");

        double outerArea = 0, holeArea = 0;
        foreach (var r in rings)
        {
            var vs = r.Vertices ?? new List<SabVertex>();
            bool closed = r.DeclaredClosed
                || (vs.Count >= 2 && Math.Abs(vs[0].X - vs[vs.Count - 1].X) < 1e-12 && Math.Abs(vs[0].Y - vs[vs.Count - 1].Y) < 1e-12);
            if (!closed)
            {
                errors.Add($"OPEN_BOUNDARY: ring({r.Role}) 미폐합 — 면적 산정 불가.");
                continue;
            }
            var distinct = vs.Take(vs.Count >= 2 && Math.Abs(vs[0].X - vs[vs.Count - 1].X) < 1e-12 && Math.Abs(vs[0].Y - vs[vs.Count - 1].Y) < 1e-12 ? vs.Count - 1 : vs.Count).ToList();
            if (distinct.Count < 3)
            {
                errors.Add($"INVALID_GEOMETRY: ring({r.Role}) 정점 3개 미만 — 면적 없음.");
                continue;
            }
            double a = Math.Abs(Shoelace(distinct));
            if (r.Role == SabRingRole.HOLE) holeArea += a; else outerArea += a;
        }

        if (req.ScaleTolerance.HasValue && req.ScaleTolerance.Value < 0)
            errors.Add("SCALE_TOLERANCE_INVALID: 축척 공차는 0 이상이어야 한다(음수 금지).");
        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(경계·CRS/단위·schema·revision 확인).");
            return new SabResult(steps, errors, diagnostics, 0, 0, unit.Name, writes, 0,
                true, true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        double sourceArea = outerArea - holeArea;
        if (sourceArea <= 0)
        {
            errors.Add("INVALID_GEOMETRY: hole 합계가 outer 이상 — 유효 면적 없음.");
            steps.Add("거절: 유효 면적 0 이하 — 무변경.");
            return new SabResult(steps, errors, diagnostics, 0, 0, unit.Name, writes, 0,
                true, true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }
        double scaled = sourceArea * req.GeometryScale * req.GeometryScale;
        double declared = scaled * unit.SquareMetersPerUnit;
        if (unit.SquareMetersPerUnit != 1.0)
            diagnostics.Add(new SabDiagnostic("UNIT_CONVERTED", unit.Name,
                "source unit² × scale² → m² → " + unit.Name + " (변환 1회)"));

        foreach (var o in others)
        {
            if (o.Vertices == null || o.Vertices.Count < 3) continue;
            if (BBoxOverlaps(rings, o.Vertices))
                diagnostics.Add(new SabDiagnostic("OVERLAP_SUSPECT", "other-catchment",
                    "bounding box 겹침 후보 — 진단만(경계 자동 수정·재작성 금지)."));
        }

        string areaText = declared.ToString("F3", CultureInfo.InvariantCulture);
        void Plan(SabField f, string val)
        {
            var prior = req.ExistingEntries?.FirstOrDefault(e => e.AppId == schema.AppId && e.Code == f.Code);
            writes.Add(new SabWrite(schema.AppId, f.Code, f.Name, prior?.Value ?? "", val));
        }
        Plan(schema.AreaField, areaText);
        Plan(schema.CatchmentField, req.CatchmentId);
        Plan(schema.UnitField, unit.Name);

        int preserved = req.ExistingEntries?.Count(e => e.AppId != schema.AppId) ?? 0;

        steps.Add($"소유역BoundaryXdata({(writes.Count > 0 ? "QUERY;EDIT" : "QUERY")}) · catchment '{req.CatchmentId}' · CRS {req.Crs} · 단위 {unit.Name}.");
        steps.Add($"면적: outer {outerArea:F3} − hole {holeArea:F3} = {sourceArea:F3} unit² → scale² {req.GeometryScale:0.####} → {scaled:F3} m² → {areaText} {unit.Name}.");
        steps.Add($"app-scoped 필드 3개(area/catchment/unit)만 계획 · 다른 앱 XData {preserved}건 보존 · 경계 생성(G-331)과 분리.");
        steps.Add("경계 재작성·자동 수정 없음 · XData 키/자료형/면적 산식의 원제품 동일성 UNKNOWN.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-332 소유역BoundaryXdata PROVENANCE]");
        sb.AppendLine("area_from_valid_geometry_only=TRUE");
        sb.AppendLine("scale_and_unit_applied_once=TRUE");
        sb.AppendLine("holes_excluded_and_multipart_summed=TRUE");
        sb.AppendLine("other_xdata_preserved=TRUE");
        sb.AppendLine("overlap_diagnostic_only=TRUE");
        sb.AppendLine("distinct_from_boundary_construction_G331=TRUE");
        sb.AppendLine("reuse=TECH-UNIT-001|TECH-XDATATYPED-001");

        var manifest = "[SUBAREABOUNDARY MANIFEST]\ncatchment=" + req.CatchmentId + "\nrevision=" + req.ExpectedRevision +
            "\ncrs=" + req.Crs + "\nunit=" + unit.Name + "\nrings=" + rings.Count +
            "\nouter=" + outerArea.ToString("F3", CultureInfo.InvariantCulture) +
            "\nhole=" + holeArea.ToString("F3", CultureInfo.InvariantCulture) +
            "\narea_declared=" + areaText + "\nscale=" + req.GeometryScale.ToString("0.####", CultureInfo.InvariantCulture) +
            "\nwrites=" + writes.Count + "\npreserved=" + preserved;

        var receipt = "[G-332 소유역BoundaryXdata RECEIPT]\nplanned_writes=" + writes.Count +
            "\nwrite_scope=AREA_FIELDS_ONLY\nboundary_geometry_unchanged=TRUE\nother_xdata_unchanged=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new SabResult(steps, errors, diagnostics, sourceArea, declared, unit.Name, writes, preserved,
            true, true, true, true, manifest, req.ActualRevision, sb.ToString(), receipt);
    }

    private static double Shoelace(IReadOnlyList<SabVertex> vs)
    {
        double sum = 0;
        for (int i = 0; i < vs.Count; i++)
        {
            var a = vs[i]; var b = vs[(i + 1) % vs.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return sum / 2.0;
    }

    private static bool BBoxOverlaps(IReadOnlyList<SabRing> rings, IReadOnlyList<SabVertex> other)
    {
        var xs = rings.SelectMany(r => r.Vertices ?? new List<SabVertex>()).Select(v => v.X).ToList();
        var ys = rings.SelectMany(r => r.Vertices ?? new List<SabVertex>()).Select(v => v.Y).ToList();
        if (xs.Count == 0) return false;
        double minX = xs.Min(), maxX = xs.Max(), minY = ys.Min(), maxY = ys.Max();
        double oMinX = other.Min(v => v.X), oMaxX = other.Max(v => v.X);
        double oMinY = other.Min(v => v.Y), oMaxY = other.Max(v => v.Y);
        return !(maxX < oMinX || oMaxX < minX || maxY < oMinY || oMaxY < minY);
    }
}