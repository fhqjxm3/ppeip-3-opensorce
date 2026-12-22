namespace ppiep.Core;

public sealed record DiffResult(string Status, string? Value, string? LeftSource, string? RightSource);

public sealed record SlopeResult(string Status, string? Value, bool? Rounded);

public sealed record DiagnosticSegment(
    int OccurrenceIndex, string OccurrenceId, string LinkId, string Direction,
    string Length, string LengthSource, string? DeltaElevation,
    DiffResult DeltaDetail, SlopeResult SlopeRatio);

public sealed record DiagnosticVisit(
    int VisitIndex, string NodeId, string Distance,
    DiffResult GroundMinusNodeInvert, DiffResult GroundMinusIncomingInvert,
    DiffResult GroundMinusOutgoingInvert, DiffResult OutgoingMinusIncoming);

public sealed record DiagnosticsReport(
    ProfileReport Profile, int SlopePrecision,
    IReadOnlyList<DiagnosticSegment> Segments, IReadOnlyList<DiagnosticVisit> Visits);

public static class ProfileDiagnostics
{
        public const string Note = "Elevation difference is end minus start in selected route direction; no hydraulic or design approval.";

    public static DiagnosticsReport Diagnose(byte[] networkRaw, byte[] routeRaw, byte[] lengthsRaw, byte[] elevationsRaw, int precision)
    {
        if (precision < 8 || precision > 100)
            throw new ArgumentException("precision must be an integer from 8 to 100");
        var profile = ProfileBuilder.Build(networkRaw, routeRaw, lengthsRaw, elevationsRaw);

        DiffResult Difference(ProfileMeasurement? left, ProfileMeasurement? right, bool applicable = true)
        {
            if (!applicable) return new DiffResult("NOT_APPLICABLE", null, null, null);
            if (left == null || right == null) return new DiffResult("MISSING", null, null, null);
            var value = BigDecimal.Parse(left.Value).Subtract(BigDecimal.Parse(right.Value));
            return new DiffResult("CALCULATED", value.ToString(), left.Source, right.Source);
        }

        var segments = new List<DiagnosticSegment>();
        foreach (var item in profile.Occurrences)
        {
            var delta = Difference(item.EndLinkInvert, item.StartLinkInvert);
            SlopeResult slope;
            if (delta.Status != "CALCULATED")
            {
                slope = new SlopeResult("MISSING", null, null);
            }
            else if (profile.DistanceUnit != profile.VerticalUnit)
            {
                slope = new SlopeResult("UNIT_MISMATCH", null, null);
            }
            else
            {
                var ratio = BigDecimal.Parse(delta.Value!).Divide(BigDecimal.Parse(item.Base.Length), precision, out bool rounded);
                slope = new SlopeResult("CALCULATED", ratio.ToString(), rounded);
            }
            segments.Add(new DiagnosticSegment(item.Base.Base.Index, item.Base.Base.Id, item.Base.Base.LinkId,
                item.Base.Base.Direction, item.Base.Length, item.Base.LengthSource, delta.Value, delta, slope));
        }

        var visits = new List<DiagnosticVisit>();
        for (int i = 0; i < profile.Visits.Count; i++)
        {
            var item = profile.Visits[i];
            visits.Add(new DiagnosticVisit(i, item.Base.Base.NodeId, item.Base.Distance,
                Difference(item.Ground, item.NodeInvert),
                Difference(item.Ground, item.IncomingLinkInvert, i > 0),
                Difference(item.Ground, item.OutgoingLinkInvert, i < profile.Visits.Count - 1),
                Difference(item.OutgoingLinkInvert, item.IncomingLinkInvert, i > 0 && i < profile.Visits.Count - 1)));
        }

        return new DiagnosticsReport(profile, precision, segments, visits);
    }
}
