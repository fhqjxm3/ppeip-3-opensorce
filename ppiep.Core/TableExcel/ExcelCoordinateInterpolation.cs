namespace ppiep.Core;


public enum CoordCrsKind { ProjectedLinear, Geographic }
public enum CoordProjectionPolicy { None, Explicit }

public sealed record XyAnchor(string RowId, double S, double X, double Y);
public sealed record XyMissing(string RowId, double S, string? XRaw, string? YRaw);

public sealed record CoordInterpRequest(
    string Revision,
    CoordCrsKind Crs,
    CoordProjectionPolicy Projection,
    string Units,
    double MaxGap,
    IReadOnlyList<XyAnchor> Anchors,
    IReadOnlyList<XyMissing> Missing);

public sealed record XyInterp(string RowId, double S, double X, double Y,
    string AnchorLo, string AnchorHi, double R, double Gap);
public sealed record XyConflict(string RowId, string Kind, string Detail);

public sealed record CoordInterpResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<XyInterp> Interpolated,
    IReadOnlyList<XyConflict> Conflicts,
    IReadOnlyList<string> MissingList,
    bool Deferred,
    string Receipt);

public static class ExcelCoordinateInterpolationEngine
{
    private static string F(double d) => d.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    public static CoordInterpResult Run(CoordInterpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var interp = new List<XyInterp>();
        var conflicts = new List<XyConflict>();
        var missingList = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("REVISION_REQUIRED: workbook snapshot/revision 필수.");
        if (string.IsNullOrWhiteSpace(req.Units)) errors.Add("UNITS_REQUIRED: 동일 단위 명시 필수.");
        if (req.Anchors.Count < 2) errors.Add("ANCHOR_REQUIRED: 관측 XY anchor 2개 이상 필수.");
        if (req.MaxGap <= 0) errors.Add("MAXGAP_REQUIRED: max gap policy 양수 필수.");
        if (errors.Count > 0) return Empty(steps, errors, "거절: 게이트 미충족.");
        steps.Add($"revision {req.Revision} · CRS {req.Crs} · 투영정책 {req.Projection} · 단위 {req.Units} · maxGap {F(req.MaxGap)}");

        var anchors = req.Anchors.OrderBy(a => a.S).ToList();
        for (int i = 1; i < anchors.Count; i++)
            if (anchors[i].S <= anchors[i - 1].S)
                errors.Add($"ORDERED_S: 물리 station 중복/비정렬 s={F(anchors[i].S)} — ordered physical s 필수.");
        if (errors.Count > 0) return Empty(steps, errors, "거절: station 정렬 위반.");
        steps.Add($"ordered physical s {anchors.Count}개 ({F(anchors[0].S)}…{F(anchors[anchors.Count - 1].S)})");

        if (req.Crs == CoordCrsKind.Geographic && req.Projection == CoordProjectionPolicy.None)
        {
            steps.Add("GEOGRAPHIC_DEFERRED: 경위도 보간은 명시 투영/정책 없으면 보류(선형결합 금지).");
            foreach (var m in req.Missing) missingList.Add(m.RowId);
            return new CoordInterpResult(steps, errors, interp, conflicts, missingList, true,
                BuildReceipt(req, 0, conflicts.Count, missingList.Count, true));
        }

        foreach (var m in req.Missing.OrderBy(x => x.S))
        {
            bool xPresent = m.XRaw != null, yPresent = m.YRaw != null;
            if (xPresent && yPresent) continue;
            if (xPresent != yPresent)
            {
                conflicts.Add(new XyConflict(m.RowId, "PARTIAL_XY_CONFLICT",
                    $"행 {m.RowId} 부분 XY(X={(xPresent ? "존재" : "빈칸")}/Y={(yPresent ? "존재" : "빈칸")}) — 원본 보존, 보간 안 함."));
                missingList.Add(m.RowId);
                continue;
            }
            XyAnchor? lo = null, hi = null;
            foreach (var a in anchors)
            {
                if (a.S < m.S) lo = a;
                else if (a.S > m.S && hi == null) hi = a;
            }
            if (lo == null || hi == null)
            {
                conflicts.Add(new XyConflict(m.RowId, "EXTRAPOLATION_REJECTED",
                    $"행 {m.RowId} s={F(m.S)} bracket 밖 — 외삽 금지."));
                missingList.Add(m.RowId);
                continue;
            }
            double gap = hi.S - lo.S;
            if (gap > req.MaxGap)
            {
                conflicts.Add(new XyConflict(m.RowId, "MAX_GAP_EXCEEDED",
                    $"행 {m.RowId} bracket gap {F(gap)} > maxGap {F(req.MaxGap)} — 보간 거절."));
                missingList.Add(m.RowId);
                continue;
            }
            double r = (m.S - lo.S) / gap;
            double x = lo.X + r * (hi.X - lo.X);
            double y = lo.Y + r * (hi.Y - lo.Y);
            interp.Add(new XyInterp(m.RowId, m.S, x, y, lo.RowId, hi.RowId, r, gap));
            steps.Add($"보간 행 {m.RowId} s={F(m.S)} r={F(r)} → X={F(x)} Y={F(y)} (anchor {lo.RowId}/{hi.RowId}, gap {F(gap)})");
        }

        return new CoordInterpResult(steps, errors, interp, conflicts, missingList, false,
            BuildReceipt(req, interp.Count, conflicts.Count, missingList.Count, false));
    }

    public static ProfileRestorePlan PlanRemoval(CoordInterpResult result, string generationFingerprint,
        string revision, string generatingOp)
    {
        var cells = new List<RestoreCell>();
        foreach (var it in result.Interpolated)
        {
            cells.Add(new RestoreCell(it.RowId + ":X", 0, RestoreField.CoordX, generationFingerprint, generationFingerprint,
                false, new PriorSnapshot(PriorSnapshotKind.Blank, ""), F(it.X)));
            cells.Add(new RestoreCell(it.RowId + ":Y", 0, RestoreField.CoordY, generationFingerprint, generationFingerprint,
                false, new PriorSnapshot(PriorSnapshotKind.Blank, ""), F(it.Y)));
        }
        return ProfileValueRestoreEngine.Plan(new RestoreRequest(revision, generatingOp, cells,
            Array.Empty<DependentEdge>(), new[] { RestoreField.CoordX, RestoreField.CoordY }));
    }

    private static CoordInterpResult Empty(List<string> steps, List<string> errors, string why)
    {
        steps.Add(why);
        return new CoordInterpResult(steps, errors, Array.Empty<XyInterp>(), Array.Empty<XyConflict>(),
            Array.Empty<string>(), false, "result=REFUSED");
    }

    private static string BuildReceipt(CoordInterpRequest req, int interpolated, int conflicts, int missing, bool deferred)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[G-090 엑셀직선보간(좌표) RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"crs={req.Crs}");
        sb.AppendLine($"projection_policy={req.Projection}");
        sb.AppendLine($"units={req.Units}");
        sb.AppendLine($"max_gap={F(req.MaxGap)}");
        sb.AppendLine($"anchors={req.Anchors.Count}");
        sb.AppendLine($"interpolated={interpolated}");
        sb.AppendLine($"conflicts={conflicts}");
        sb.AppendLine($"missing_remaining={missing}");
        sb.AppendLine($"deferred={(deferred ? "GEOGRAPHIC_DEFERRED" : "FALSE")}");
        sb.AppendLine("xy_independent_linear=TRUE");
        sb.AppendLine("extrapolation=FORBIDDEN");
        sb.AppendLine("partial_xy=PRESERVE_CONFLICT");
        sb.AppendLine("removal=FINGERPRINT_MATCH_ONLY");
        sb.AppendLine("output=NEW_FILE_ONLY (원본 불변·미지정 시 무쓰기)");
        return sb.ToString();
    }
}
