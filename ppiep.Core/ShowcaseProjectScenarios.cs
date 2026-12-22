using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public enum ShowcaseProjectKind
{
    StandardProfile,
    JejuWater,
    BusanSewer,
    KoreaGis,
    SyntheticNextPipe
}

public enum ShowcaseRunMode
{
    Standard,
    Validation
}

public sealed record ShowcaseSegment2D(
    double X1, double Y1, double X2, double Y2, string Layer, short ColorIndex);

public sealed record ShowcaseCircle2D(
    double Cx, double Cy, double Radius, string Layer, short ColorIndex);

public sealed record ShowcaseLabel2D(
    double X, double Y, string Text, double Height, string Layer, short ColorIndex, bool Centered = false);

public sealed record ShowcaseDrawingPlan(
    string ProjectTitle,
    string Summary,
    IReadOnlyList<ShowcaseSegment2D> Segments,
    IReadOnlyList<ShowcaseCircle2D> Circles,
    IReadOnlyList<ShowcaseLabel2D> Labels,
    IReadOnlyList<string> Artifacts,
    IReadOnlyList<string> KdsBadges);

public static class ShowcaseDrawingPlanTransform
{
    public static (double MinX, double MinY, double MaxX, double MaxY) GetBounds(ShowcaseDrawingPlan? plan)
    {
        if (plan == null) return (0.0, 0.0, 0.0, 0.0);

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;

        void Include(double x, double y)
        {
            if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y)) return;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        if (plan.Segments != null)
        {
            foreach (var s in plan.Segments)
            {
                Include(s.X1, s.Y1);
                Include(s.X2, s.Y2);
            }
        }
        if (plan.Circles != null)
        {
            foreach (var c in plan.Circles)
            {
                double r = Math.Max(0.0, double.IsNaN(c.Radius) || double.IsInfinity(c.Radius) ? 0.0 : c.Radius);
                Include(c.Cx - r, c.Cy - r);
                Include(c.Cx + r, c.Cy + r);
            }
        }
        if (plan.Labels != null)
        {
            foreach (var lb in plan.Labels)
                Include(lb.X, lb.Y);
        }

        if (double.IsPositiveInfinity(minX)) return (0.0, 0.0, 0.0, 0.0);
        return (minX, minY, maxX, maxY);
    }

    public static ShowcaseDrawingPlan AnchorBottomLeft(ShowcaseDrawingPlan plan, double targetX, double targetY)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (double.IsNaN(targetX) || double.IsInfinity(targetX)) targetX = 0.0;
        if (double.IsNaN(targetY) || double.IsInfinity(targetY)) targetY = 0.0;

        var (minX, minY, _, _) = GetBounds(plan);
        bool hasAny = (plan.Segments?.Count ?? 0) > 0
            || (plan.Circles?.Count ?? 0) > 0
            || (plan.Labels?.Count ?? 0) > 0;
        if (!hasAny) return plan;

        double dx = targetX - minX;
        double dy = targetY - minY;
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9) return plan;

        IReadOnlyList<ShowcaseSegment2D> segs = plan.Segments == null
            ? Array.Empty<ShowcaseSegment2D>()
            : plan.Segments.Select(s => s with { X1 = s.X1 + dx, Y1 = s.Y1 + dy, X2 = s.X2 + dx, Y2 = s.Y2 + dy }).ToList();
        IReadOnlyList<ShowcaseCircle2D> circs = plan.Circles == null
            ? Array.Empty<ShowcaseCircle2D>()
            : plan.Circles.Select(c => c with { Cx = c.Cx + dx, Cy = c.Cy + dy }).ToList();
        IReadOnlyList<ShowcaseLabel2D> labs = plan.Labels == null
            ? Array.Empty<ShowcaseLabel2D>()
            : plan.Labels.Select(lb => lb with { X = lb.X + dx, Y = lb.Y + dy }).ToList();

        return plan with { Segments = segs, Circles = circs, Labels = labs };
    }
}

public static class ShowcaseProjectScenarios
{
    public static ShowcaseDrawingPlan RunStandardOrBusanProfile(
        ShowcaseProfileScenario scenario,
        bool includeEarthwork,
        double verticalExaggeration = 10.0,
        bool prepareSteps = true)
    {
        if (prepareSteps)
        {
            scenario.OpenSample();
            scenario.CreateBundle();
            scenario.CreateStationTemplate();
        }
        var (lines, diagSummary) = scenario.Diagnose();

        var invertLines = lines.Where(l => !l.IsGround).OrderBy(l => l.StartDistance).ToArray();
        var groundLines = lines.Where(l => l.IsGround).OrderBy(l => l.StartDistance).ToArray();
        double minElev = lines.Min(l => Math.Min(l.StartElevation, l.EndElevation));
        double datum = Math.Floor(minElev) - 2.0;
        double maxDist = lines.Max(l => l.EndDistance);

        double MapY(double elev) => (elev - datum) * verticalExaggeration;

        var segments = new List<ShowcaseSegment2D>();
        var circles = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>();
        var badges = new List<string>();
        var artifacts = new List<string>();

        const string lGround = "PPIEP_PROFILE_GROUND";
        const string lPipe = "PPIEP_PROFILE_PIPE";
        const string lMh = "PPIEP_PROFILE_MH";
        const string lBand = "PPIEP_PROFILE_BAND";
        const string lBadge = "PPIEP_KDS_BADGE";

        const double pipeOdM = 0.50;
        const double diamMm = 500.0;

        foreach (var g in groundLines)
            segments.Add(new ShowcaseSegment2D(g.StartDistance, MapY(g.StartElevation),
                g.EndDistance, MapY(g.EndElevation), lGround, 2));

        for (int i = 0; i < invertLines.Length; i++)
        {
            var p = invertLines[i];
            short color = (short)(i == 0 ? 4 : 3);
            segments.Add(new ShowcaseSegment2D(p.StartDistance, MapY(p.StartElevation),
                p.EndDistance, MapY(p.EndElevation), lPipe, color));
            segments.Add(new ShowcaseSegment2D(p.StartDistance, MapY(p.StartElevation + pipeOdM),
                p.EndDistance, MapY(p.EndElevation + pipeOdM), lPipe, color));

            double span = p.EndDistance - p.StartDistance;
            if (span > 75.0)
                badges.Add($"[KDS 61] 구간{i + 1} L={span:0.#}m > D500 최대간격 75m (보조맨홀 검토)");
        }

        var stations = new List<(string Name, double Dist, double Ground, double Invert)>();
        for (int i = 0; i < invertLines.Length; i++)
        {
            var inv = invertLines[i];
            var grd = groundLines[i];
            stations.Add((i == 0 ? "No.0" : "No.4", inv.StartDistance, grd.StartElevation, inv.StartElevation));
            if (i == invertLines.Length - 1)
                stations.Add(("No.10", inv.EndDistance, grd.EndElevation, inv.EndElevation));
        }

        double bandRowH = 6.5;
        double bandTop = -8.0;
        int bandRows = 6;
        double bandBottom = bandTop - bandRowH * bandRows;
        double labelLeft = -42.0;

        double bandRight = maxDist + 24.0;
        string[] bandTitles = { "측점", "지반고(m)", "관저고(m)", "토피고(m)", "구배(%)", "관경(mm)" };
        for (int r = 0; r <= bandRows; r++)
        {
            double y = bandTop - r * bandRowH;
            segments.Add(new ShowcaseSegment2D(labelLeft, y, bandRight, y, lBand, 7));
            if (r < bandRows)
                labels.Add(new ShowcaseLabel2D(labelLeft * 0.5, y - bandRowH * 0.5, bandTitles[r], 2.3, lBand, 7, Centered: true));
        }
        segments.Add(new ShowcaseSegment2D(labelLeft, bandTop, labelLeft, bandBottom, lBand, 7));
        segments.Add(new ShowcaseSegment2D(0.0, bandTop, 0.0, bandBottom, lBand, 7));
        segments.Add(new ShowcaseSegment2D(bandRight, bandTop, bandRight, bandBottom, lBand, 7));

        double minCover = double.MaxValue;
        for (int i = 0; i < stations.Count; i++)
        {
            var st = stations[i];
            double yGround = MapY(st.Ground);
            double yInvert = MapY(st.Invert);
            double cover = st.Ground - (st.Invert + pipeOdM);
            minCover = Math.Min(minCover, cover);

            segments.Add(new ShowcaseSegment2D(st.Dist - 1.2, yGround, st.Dist - 1.2, yInvert, lMh, 1));
            segments.Add(new ShowcaseSegment2D(st.Dist + 1.2, yGround, st.Dist + 1.2, yInvert, lMh, 1));
            segments.Add(new ShowcaseSegment2D(st.Dist - 1.2, yInvert, st.Dist + 1.2, yInvert, lMh, 1));
            circles.Add(new ShowcaseCircle2D(st.Dist, yGround + 1.5, 1.5, lMh, 1));
            segments.Add(new ShowcaseSegment2D(st.Dist, bandTop, st.Dist, bandBottom, lBand, 8));

            double tx = st.Dist + 12.0;
            labels.Add(new ShowcaseLabel2D(tx, bandTop - bandRowH * 0.5, st.Name, 2.2, lBand, 7, Centered: true));
            labels.Add(new ShowcaseLabel2D(tx, bandTop - bandRowH * 1.5, st.Ground.ToString("0.00", CultureInfo.InvariantCulture), 2.1, lBand, 2, Centered: true));
            labels.Add(new ShowcaseLabel2D(tx, bandTop - bandRowH * 2.5, st.Invert.ToString("0.00", CultureInfo.InvariantCulture), 2.1, lBand, 4, Centered: true));
            labels.Add(new ShowcaseLabel2D(tx, bandTop - bandRowH * 3.5, cover.ToString("0.00", CultureInfo.InvariantCulture), 2.1, lBand, cover >= 1.2 ? (short)3 : (short)1, Centered: true));

            if (i < invertLines.Length)
            {
                var seg = invertLines[i];
                double slopePct = (seg.EndElevation - seg.StartElevation) / (seg.EndDistance - seg.StartDistance) * 100.0;
                double midX = 0.5 * (seg.StartDistance + seg.EndDistance);
                labels.Add(new ShowcaseLabel2D(midX, bandTop - bandRowH * 4.5, slopePct.ToString("0.00", CultureInfo.InvariantCulture) + "%", 2.1, lBand, 3, Centered: true));
                labels.Add(new ShowcaseLabel2D(midX, bandTop - bandRowH * 5.5, "D" + diamMm.ToString("0", CultureInfo.InvariantCulture), 2.1, lBand, 7, Centered: true));
            }
        }

        badges.Add(minCover >= 1.2
            ? $"[KDS 61] 최소토피 {minCover:0.00}m >= 1.20m PASS"
            : $"[KDS 61] 최소토피 {minCover:0.00}m < 1.20m FAIL");

        string title = includeEarthwork
            ? "부산 하수도 실무 시연 — 종단면도(V:H=10:1) + 각주공식 토공 + KDS 61"
            : "표준 오수관로 종단면도(V:H=10:1) + 띠표 + KDS 61 검토";
        double topY = MapY(lines.Max(l => Math.Max(l.StartElevation, l.EndElevation))) + 14.0;
        labels.Add(new ShowcaseLabel2D(labelLeft, topY, title, 3.8, lBadge, 7));

        string earthSummary = "";
        if (includeEarthwork)
        {
            var xscReq = new XscRequest(
                XscMode.CREATE, "BUSAN-R1", "BUSAN-S1", "rev1", "rev1", true, true, "m", "KVD2002",
                stations.Select(s => new XscStation(s.Name, s.Dist, s.Ground, s.Invert)).ToArray(),
                "D500", true, pipeOdM, "PE", true, 1.3, true, 0.2,
                Array.Empty<XscMaterialInterval>(), XscIntegration.PRISMOID, true, true, "1:500",
                true, 0.0, true, false, false, false, false, false, true);
            var xscRes = PipeCrossSectionEngine.Run(xscReq);
            double totalPrismoid = xscRes.Volumes.Where(v => v.Volume.HasValue).Sum(v => v.Volume!.Value);

            var egPts = new[] { new EwqPoint(-3, stations[0].Ground), new EwqPoint(3, stations[0].Ground) };
            var fgPts = new[] { new EwqPoint(-3, stations[0].Invert), new EwqPoint(3, stations[0].Invert + 1.0) };
            var ewqRes = EarthworkSectionEngine.Run(new EwqRequest(
                "BUSAN-P1", "rev1", "rev1",
                new[]
                {
                    new EwqSection("S0", 0, egPts, fgPts, -3, 3, EwqSurveyState.SURVEYED, new[] { new EwqMask("SOIL", -3, 3) }),
                    new EwqSection("S1", 80, egPts, fgPts, -3, 3, EwqSurveyState.SURVEYED, new[] { new EwqMask("SOIL", -3, 3) }),
                },
                Array.Empty<EwqCheckGap>(),
                new EwqPolicy(EwqWidthMode.FIXED_TOP_WIDTH, 2.0, 1.3, 2.5, null, EwqQuantityMethod.AVERAGE_END_AREA),
                EwqDimMode.DIMENSION, "v1", 5, 5, false, 1e-9));

            earthSummary = $" · 각주공식 터파기 {totalPrismoid:0.0}m³ · 토공절토 {ewqRes.TotalCutVolume:0.0}m³";
            string manifestPath = Path.Combine(scenario.Folder, "busan_sewer_validation.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
            {
                project = "BusanSewer",
                prismoid_excavation_m3 = totalPrismoid,
                earthwork_cut_m3 = ewqRes.TotalCutVolume,
                min_cover_m = minCover,
                kds_badges = badges
            }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            artifacts.Add(manifestPath);
        }

        for (int i = 0; i < badges.Count; i++)
            labels.Add(new ShowcaseLabel2D(labelLeft, topY - 4.8 * (i + 1), badges[i], 2.5, lBadge, 3));

        return new ShowcaseDrawingPlan(
            title,
            diagSummary + earthSummary + " · " + string.Join(" / ", badges),
            segments, circles, labels, artifacts, badges);
    }

    public static ShowcaseDrawingPlan RunJejuWaterProject(string folder)
    {
        Directory.CreateDirectory(folder);
        string inpPath = Path.Combine(folder, "jeju_water.inp");
        static NetinpNodeBinding B(string raw, string h) => new(raw, h, "jeju-doc", "rev-1", Array.Empty<XdataGroup>());

        var nodes = new[]
        {
            new NetinpNode(B("r1", "R1"), NetinpNodeKind.Reservoir, 0.0, 0, 20, 0, "", 35.0),
            new NetinpNode(B("t1", "T1"), NetinpNodeKind.Tank, 45.0, 120, 80, 0, "", 0.0, 3.0, 0.5, 5.0, 12.0, 0.0),
            new NetinpNode(B("j1", "J1"), NetinpNodeKind.Junction, 18.0, 120, 20, 5.0, "", 0.0),
            new NetinpNode(B("j2", "J2"), NetinpNodeKind.Junction, 16.0, 240, 20, 5.0, "", 0.0),
            new NetinpNode(B("j3", "J3"), NetinpNodeKind.Junction, 14.0, 340, 20, 10.0, "", 0.0),
        };
        var links = new[]
        {
            new NetinpLink(B("pm1", "PM1"), NetinpLinkKind.Pump, "r1", "j1", 0, 0, 0, 0, 0, "", "", "C_PUMP"),
            new NetinpLink(B("p1", "P1"), NetinpLinkKind.Pipe, "j1", "j2", 120, 120, 250, 130, 0, "", "", ""),
            new NetinpLink(B("p2", "P2"), NetinpLinkKind.Pipe, "j1", "t1", 60, 60, 250, 130, 0, "", "", ""),
            new NetinpLink(B("v1", "V1"), NetinpLinkKind.Valve, "j2", "j3", 0, 0, 200, 0, 0.2, "GPV", "C_GPV", ""),
        };
        var curves = new[]
        {
            new CurveDef("C_PUMP", new[] { (0.0, 40.0), (20.0, 35.0), (40.0, 20.0) }),
            new CurveDef("C_GPV", new[] { (0.0, 0.0), (20.0, 2.0), (40.0, 8.0) }),
        };

        var res = NetinpMakerEngine.Run(new NetinpMakerRequest(
            nodes, links, NetinpIdMode.Handle, "", "", "jeju-doc", "rev-1",
            "epanet-2.2", HydraulicUnits.LPS, RoughnessLaw.HazenWilliams, "EPSG:5186",
            NetinpBoundaryPolicy.BlockMissing, Array.Empty<PatternDef>(), curves,
            false, inpPath, false, "", "jeju-src-1"));

        if (res.Errors.Count > 0)
            throw new InvalidOperationException("제주 상수도 INP 생성 실패: " + string.Join("; ", res.Errors));

        var pos = nodes.ToDictionary(n => n.Binding.RawExternalId, n => (n.X, n.Y));
        var segments = new List<ShowcaseSegment2D>();
        var circles = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>();

        foreach (var l in links)
        {
            var (x1, y1) = pos[l.FromRawId];
            var (x2, y2) = pos[l.ToRawId];
            short col = l.Kind == NetinpLinkKind.Pipe ? (short)4 : l.Kind == NetinpLinkKind.Pump ? (short)1 : (short)3;
            segments.Add(new ShowcaseSegment2D(x1, y1, x2, y2, "PPIEP_HYD_WATER", col));
            labels.Add(new ShowcaseLabel2D((x1 + x2) / 2, (y1 + y2) / 2 + 4.0,
                $"{l.Binding.Handle} ({l.Kind})", 3.2, "PPIEP_HYD_WATER", col));
        }
        foreach (var n in nodes)
        {
            double rad = n.Kind == NetinpNodeKind.Tank ? 6.0 : 3.5;
            short col = n.Kind == NetinpNodeKind.Tank ? (short)5 : (short)2;
            circles.Add(new ShowcaseCircle2D(n.X, n.Y, rad, "PPIEP_HYD_WATER", col));
            labels.Add(new ShowcaseLabel2D(n.X - 6.0, n.Y - 9.0,
                $"{n.Binding.Handle} EL={n.Elevation:0.#}", 3.0, "PPIEP_HYD_WATER", 7));
        }
        string title = "제주 상수도 실무 시연 — NetinpMaker(EPANET 2.2: 배수지·펌프·GPV밸브)";
        var badges = new[] { "[EPANET 2.2] [TANKS] 7필드 + [PUMPS] HEAD + [VALVES] GPV + LPS D250mm" };
        labels.Add(new ShowcaseLabel2D(0, 102, title, 4.2, "PPIEP_KDS_BADGE", 7));
        labels.Add(new ShowcaseLabel2D(0, 95, badges[0], 3.0, "PPIEP_KDS_BADGE", 3));

        string valPath = Path.Combine(folder, "jeju_water_validation.json");
        File.WriteAllText(valPath, JsonSerializer.Serialize(new
        {
            project = "JejuWater",
            inp_path = inpPath,
            receipt = res.InpReceipt,
            nodes = nodes.Length,
            links = links.Length
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        return new ShowcaseDrawingPlan(
            title,
            $"노드 {nodes.Length} · 링크 {links.Length} · {Path.GetFileName(inpPath)} 생성 완료",
            segments, circles, labels, new[] { inpPath, res.ManifestPath, valPath }, badges);
    }

    public static ShowcaseDrawingPlan RunKoreaGisProject(string folder)
    {
        Directory.CreateDirectory(folder);
        var lShape = new[]
        {
            new PqPoint(0, 0), new PqPoint(60, 0), new PqPoint(60, 30),
            new PqPoint(30, 30), new PqPoint(30, 60), new PqPoint(0, 60),
        };
        var catchRes = CatchmentBoundaryEngine.Run(new CthRequest(
            CthMethod.USER_POLYGON, "KR-GIS-CATCH", "r1", "r1",
            new[] { new CthSeed("URBAN-L", new PqPoint(15, 15), lShape, null) },
            lShape, "EPSG:5186", "EPSG:5186", null, CthSingletonPolicy.ASSIGN_ALL, null, true, 1e-9));

        double dxSlope = 10.0 * Math.Tan(15.5 * Math.PI / 180.0);
        var slopeRes = SlopeAnalysisEngine.Run(new SlpRequest(
            "KR-TERRAIN", "r1", "r1", 0, 0, 10, 10,
            new[]
            {
                new SlpCell(0, 0, 5, 5, 0, true),
                new SlpCell(1, 0, 15, 5, dxSlope, true),
                new SlpCell(0, 1, 5, 15, 0, true),
            },
            new SlpRect("ROI", 5, 0, 10, 10),
            new[] { new SlpRect("OUT", 0, 0, 4, 10) },
            "EPSG:5186", SlpUnit.DEGREE, SlpAggregation.AREA_WEIGHTED_MEAN,
            SlpClassifyOrder.BEFORE_AGGREGATE, new[] { 5.0, 15.0, 25.0 }, false, 1e-9));

        var eg = new TinDataset("EG", "r1",
            new[] { new TinVertex(0, 0, 10), new TinVertex(11, 0, 10), new TinVertex(11, 11, 10), new TinVertex(0, 11, 10) },
            Array.Empty<TinRing>(), new[] { new TinTriangle(0, 1, 2), new TinTriangle(0, 2, 3) });
        var fg = new TinDataset("FG", "r1",
            new[] { new TinVertex(0, 0, 8), new TinVertex(11, 0, 8), new TinVertex(11, 11, 8), new TinVertex(0, 11, 8) },
            Array.Empty<TinRing>(), new[] { new TinTriangle(0, 1, 2), new TinTriangle(0, 2, 3) });
        var cfRes = CutFillVolumeEngine.Run(new CfvRequest(
            eg, fg, "EPSG:5186", "KVD2002", "m", 0, 0, 10.6, 10.6,
            "UNION", 1.0, "TOL_DEFAULT", true, CfvMode.Plan, "r1", "r1"));

        var segments = new List<ShowcaseSegment2D>();
        var labels = new List<ShowcaseLabel2D>();
        for (int i = 0; i < lShape.Length; i++)
        {
            var a = lShape[i];
            var b = lShape[(i + 1) % lShape.Length];
            segments.Add(new ShowcaseSegment2D(a.X, a.Y, b.X, b.Y, "PPIEP_GIS_CATCHMENT", 5));
        }
        double rx = 75.0;
        segments.Add(new ShowcaseSegment2D(rx, 0, rx + 10.6, 0, "PPIEP_EARTHWORK", 3));
        segments.Add(new ShowcaseSegment2D(rx + 10.6, 0, rx + 10.6, 10.6, "PPIEP_EARTHWORK", 3));
        segments.Add(new ShowcaseSegment2D(rx + 10.6, 10.6, rx, 10.6, "PPIEP_EARTHWORK", 3));
        segments.Add(new ShowcaseSegment2D(rx, 10.6, rx, 0, "PPIEP_EARTHWORK", 3));

        double catchArea = catchRes.Cells.Sum(c => c.Area);
        string title = "국내 GIS 실무 시연 — 오목 유역(X-슬랩) + 경사도(°) + 비정수 TIN 절성토";
        var badges = new[]
        {
            $"[GIS] L자 오목 유역면적={catchArea:0.##}m² (피복 {catchRes.CoveredRatio:P0})",
            $"[경사] 15~25° 등급={slopeRes.ClassAreas[2].Area:0.##}m² · [TIN] ROI={cfRes.ValidDomainArea:0.##}m² / 절토={cfRes.CutVolume:0.##}m³",
        };
        labels.Add(new ShowcaseLabel2D(0, 72, title, 3.2, "PPIEP_KDS_BADGE", 7));
        labels.Add(new ShowcaseLabel2D(0, 66, badges[0], 2.4, "PPIEP_KDS_BADGE", 5));
        labels.Add(new ShowcaseLabel2D(0, 61, badges[1], 2.4, "PPIEP_KDS_BADGE", 3));

        string valPath = Path.Combine(folder, "korea_gis_validation.json");
        File.WriteAllText(valPath, JsonSerializer.Serialize(new
        {
            project = "KoreaGis",
            concave_catchment_area_m2 = catchArea,
            slope_degree_c2_area_m2 = slopeRes.ClassAreas[2].Area,
            tin_roi_domain_m2 = cfRes.ValidDomainArea,
            tin_cut_volume_m3 = cfRes.CutVolume
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        return new ShowcaseDrawingPlan(
            title,
            string.Join(" · ", badges),
            segments, Array.Empty<ShowcaseCircle2D>(), labels, new[] { valPath }, badges);
    }
}
