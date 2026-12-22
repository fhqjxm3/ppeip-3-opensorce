using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record AevAttr(string Tag, string Value, bool IsConstant);
public sealed record AevBlock(string Handle, double AnchorX, double AnchorY, IReadOnlyList<AevAttr> Attributes);

public sealed record AevRequest(
    string ExpectedSurfaceRevision, string SelectedTag, string ValueFormat,
    TinDataset Surface, IReadOnlyList<AevBlock> Blocks);

public sealed record AevSample(string Handle, double X, double Y, bool Found, double? Elevation, int TriangleIndex, string Source);
public sealed record AevChange(string Handle, string Tag, string OldValue, string NewValue);
public sealed record AevSkip(string Handle, string Kind, string Detail);

public sealed record AevResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<AevSample> Samples,
    IReadOnlyList<AevChange> Changes, IReadOnlyList<AevSkip> Skips,
    int ChangedCount, int SkippedCount,
    bool OnlySelectedTag, bool GeometryPreserved, bool FailedKeepsOld, bool NoFakeZero, bool RawDisplaySeparated,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class AttbElevEngine
{
    public static AevResult Run(AevRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var samples = new List<AevSample>();
        var changes = new List<AevChange>();
        var skips = new List<AevSkip>();

        var blocks = req.Blocks ?? new List<AevBlock>();
        var surf = req.Surface;

        if (surf == null) errors.Add("UNSUPPORTED: TinDataset 없음 — 표고 표본 불가.");
        else if (string.IsNullOrWhiteSpace(req.ExpectedSurfaceRevision) || req.ExpectedSurfaceRevision != surf.Revision)
            errors.Add($"STALE_SURFACE: surface revision '{surf.Revision}' ≠ expected '{req.ExpectedSurfaceRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.SelectedTag)) errors.Add("UNSUPPORTED: 대상 TAG 미지정.");
        if (string.IsNullOrWhiteSpace(req.ValueFormat)) errors.Add("UNSUPPORTED: 표시 서식(F2 등) 미지정 — raw/display 분리 규칙 적용 불가.");
        if (blocks.Count == 0) errors.Add("INCOMPLETE_INPUT: 대상 블록 없음.");
        var dup = blocks.GroupBy(b => b.Handle).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dup.Count > 0) errors.Add("AMBIGUOUS: 블록 handle 중복(" + string.Join(",", dup.Take(3)) + ") — 대상 identity 불명.");
        foreach (var b in blocks)
            if (double.IsNaN(b.AnchorX) || double.IsNaN(b.AnchorY))
                errors.Add("UNSUPPORTED: block '" + b.Handle + "' anchor 비유한값 — 표본 위치 불명.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(surface revision·TAG·서식·블록 identity 확인).");
            return new AevResult(steps, errors, samples, changes, skips, 0, 0, true, true, true, true, true,
                "", surf?.Revision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        var verts = surf!.Vertices ?? new List<TinVertex>();
        var tris = surf.Triangles ?? new List<TinTriangle>();

        foreach (var b in blocks)
        {
            var attr = b.Attributes?.FirstOrDefault(a => a.Tag == req.SelectedTag);
            if (attr == null)
            {
                skips.Add(new AevSkip(b.Handle, "TAG_NOT_FOUND", "선택 TAG 속성 없음 — 속성 생성 금지·기존 값 유지"));
                samples.Add(new AevSample(b.Handle, b.AnchorX, b.AnchorY, false, null, -1, "NONE"));
                continue;
            }
            if (attr.IsConstant)
            {
                skips.Add(new AevSkip(b.Handle, "CONSTANT_ATTRIBUTE", "상수 속성은 값 변경 불가(중첩/상수 capability 별도)"));
                samples.Add(new AevSample(b.Handle, b.AnchorX, b.AnchorY, false, null, -1, "CONSTANT"));
                continue;
            }
            bool found = false;
            double z = 0;
            int tri = -1;
            for (int i = 0; i < tris.Count; i++)
            {
                if (TryBarycentric(verts, tris[i], b.AnchorX, b.AnchorY, out var wz)) { found = true; z = wz; tri = i; break; }
            }
            samples.Add(new AevSample(b.Handle, b.AnchorX, b.AnchorY, found, found ? z : (double?)null, tri, found ? "TIN_BARYCENTRIC" : "NONE"));
            if (!found)
            {
                skips.Add(new AevSkip(b.Handle, "NO_SAMPLE", "TIN 유효영역 밖/삼각형 없음 — 기존 값 유지(가짜 0 금지)"));
                continue;
            }
            string display = z.ToString(req.ValueFormat, CultureInfo.InvariantCulture);
            if (!string.Equals(attr.Value, display, StringComparison.Ordinal))
                changes.Add(new AevChange(b.Handle, req.SelectedTag, attr.Value ?? "", display));
        }

        steps.Add($"AttbElev(PLAN;EDIT) · surface '{surf.Id}' rev {surf.Revision} · TAG '{req.SelectedTag}' · 서식 '{req.ValueFormat}' · 블록 {blocks.Count}.");
        steps.Add($"표본 성공 {samples.Count(s => s.Found)} · 변경 {changes.Count} · skip {skips.Count}(NO_SAMPLE {skips.Count(s => s.Kind == "NO_SAMPLE")}).");
        steps.Add("선택 TAG만 수정 · 블록 삽입 geometry/다른 TAG 불변 · 실패 시 기존 값 보존(가짜 0 금지) · raw 수치와 display 문자열 분리.");
        steps.Add("중첩·상수 속성 capability 및 호스트 revision/동시 변경 처리는 UNKNOWN(추정 금지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-008 AttbElev PROVENANCE]");
        sb.AppendLine("only_selected_tag_modified=TRUE");
        sb.AppendLine("block_insertion_geometry_preserved=TRUE");
        sb.AppendLine("failed_query_keeps_former_value=TRUE");
        sb.AppendLine("never_writes_fake_zero=TRUE");
        sb.AppendLine("raw_number_and_display_separated=TRUE");
        sb.AppendLine("reuse=TECH-CAD-001|TECH-DATA-001|TECH-TIN-001");

        var manifest = "[ATTBELEV MANIFEST]\nsurface=" + surf.Id + "\nrevision=" + surf.Revision +
            "\ntag=" + req.SelectedTag + "\nformat=" + req.ValueFormat + "\nblocks=" + blocks.Count +
            "\nsampled=" + samples.Count(s => s.Found) + "\nchanges=" + changes.Count + "\nskips=" + skips.Count;

        var receipt = "[G-008 AttbElev RECEIPT]\nplanned_changes=" + changes.Count +
            "\nwrite_scope=SELECTED_TAG_ONLY\ngeometry_unchanged=TRUE\nfailed_values_preserved=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new AevResult(steps, errors, samples, changes, skips, changes.Count, skips.Count,
            true, true, true, true, true, manifest, surf.Revision, sb.ToString(), receipt);
    }

    private static bool TryBarycentric(IReadOnlyList<TinVertex> vs, TinTriangle t, double x, double y, out double z)
    {
        z = 0;
        if (t.A < 0 || t.B < 0 || t.C < 0 || t.A >= vs.Count || t.B >= vs.Count || t.C >= vs.Count) return false;
        var a = vs[t.A]; var b = vs[t.B]; var c = vs[t.C];
        double den = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
        if (Math.Abs(den) < 1e-15) return false;
        double w1 = ((b.Y - c.Y) * (x - c.X) + (c.X - b.X) * (y - c.Y)) / den;
        double w2 = ((c.Y - a.Y) * (x - c.X) + (a.X - c.X) * (y - c.Y)) / den;
        double w3 = 1.0 - w1 - w2;
        const double eps = 1e-12;
        if (w1 < -eps || w2 < -eps || w3 < -eps) return false;
        z = w1 * a.Z + w2 * b.Z + w3 * c.Z;
        return true;
    }
}