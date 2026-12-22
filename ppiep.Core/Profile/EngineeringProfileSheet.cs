using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed record ProfileStationPoint(
    string Name,
    double Distance,
    double Ground,
    double Invert,
    double DiameterMm = 500.0);

public sealed record ProfileSheetData(
    string WorkbookName,
    string SheetName,
    string Revision,
    IReadOnlyList<ProfileStationPoint> Stations,
    string Unit = "m",
    string Datum = "KVD2002",
    bool IsAssumedElevation = false,
    PlanPipeService? LinkedPipeService = null,
    int? LinkedDiameterMm = null,
    string? LinkedPipeMaterial = null,
    string? LinkedSourceHandle = null);

public static class ProfileExcelLoader
{
    private static readonly string[] NameAliases = { "측점", "노드", "node_id", "node", "맨홀", "mh", "station_id" };
    private static readonly string[] DistanceAliases = { "station", "누가거리", "거리", "dist", "chainage" };
    private static readonly string[] LengthAliases = { "연장", "길이", "length", "span" };
    private static readonly string[] GroundAliases = { "지반고", "ground", "eg", "시점지반", "종점지반", "지반", "표고" };
    private static readonly string[] InvertAliases = { "관저고", "invert", "node_inv", "end_inv", "시점관저", "종점관저", "계획고", "fg" };
    private static readonly string[] DiameterAliases = { "관경", "diameter", "diam", "구경", "내경", "dia" };
    private static readonly string[] ServiceAliases = { "용도", "서비스", "관로용도" };
    private static readonly string[] MaterialAliases = { "관종", "재질", "관재질" };

        public static (int ServiceIndex, string? ConflictWarning) ClassifyServiceFromNames(
        string? sheetName, string? fileName, int fallbackIndex)
    {
        static int? Classify(string? name)
        {
            if (name is null || name.Length == 0) return null;
            if (name.IndexOf("우수", StringComparison.Ordinal) >= 0) return 1;
            if (name.IndexOf("합류", StringComparison.Ordinal) >= 0) return 2;
            if (name.IndexOf("상수", StringComparison.Ordinal) >= 0) return 3;
            if (name.IndexOf("오수", StringComparison.Ordinal) >= 0) return 0;
            return null;
        }

        static string ServiceName(int index) => index switch
        {
            0 => "오수",
            1 => "우수",
            2 => "합류",
            3 => "상수",
            _ => "미분류",
        };

        int? sheetService = Classify(sheetName);
        int? fileService = Classify(fileName);
        if (sheetService.HasValue && fileService.HasValue && sheetService.Value != fileService.Value)
        {
            return (sheetService.Value,
                $"시트명({ServiceName(sheetService.Value)})과 파일명({ServiceName(fileService.Value)})의 관로 용도가 달라 시트 기준({ServiceName(sheetService.Value)})으로 선택했습니다.");
        }

        return (sheetService ?? fileService ?? fallbackIndex, null);
    }

        public static IReadOnlyList<ProfileSheetData> LoadSheets(string xlsxPath)
    {
        if (string.IsNullOrWhiteSpace(xlsxPath) || !File.Exists(xlsxPath))
        {
            throw new FileNotFoundException("Excel 종단 파일을 찾을 수 없습니다.", xlsxPath);
        }

        var sheets = new List<ProfileSheetData>();
        using var fs = new FileStream(xlsxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var wb = new XLWorkbook(fs);
        string wbName = Path.GetFileName(xlsxPath);

        foreach (IXLWorksheet ws in wb.Worksheets)
        {
            ProfileSheetData? parsed = TryParseWorksheet(wbName, ws);
            if (parsed != null && parsed.Stations.Count >= 2)
            {
                sheets.Add(parsed);
            }
        }

        if (sheets.Count == 0)
        {
            throw new InvalidOperationException(
                "유효한 종단 시트를 찾지 못했습니다(필수 열: 측점/노드, 누가거리 또는 연장, 지반고, 관저고).");
        }

        return sheets;
    }

        public static ProfileSheetData LoadEmbeddedSampleSheet(string sheetNameOverride = "표준오수관로")
    {
        var steps = new (string LinkId, string Direction)[] { ("P", "FORWARD"), ("Q", "FORWARD") };
        FlowSheetReader.ParsedSheet parsed = FlowSheetReader.Read(
            ShowcaseSample.SewerProfileXlsx,
            "수리",
            ShowcaseSample.Mapping,
            steps,
            allowCachedFormulas: false);

        ProfileFileResult res = ProfileFileGenerator.Generate(parsed, steps, "수리", "m", "0", "KVD2002");

        var stations = new List<ProfileStationPoint>();
        double lastDist = double.NegativeInfinity;
        string[] defaultNames = { "No.0", "No.4", "No.10" };

        foreach (ProfileRow row in res.Rows.OrderBy(r => r.Station).ThenBy(r => r.VisitId))
        {
            double dist = (double)row.Station;
            if (stations.Count > 0 && Math.Abs(dist - lastDist) < 1e-6)
            {
                continue;
            }

            if (!TryParseDouble(row.Ground, out double ground) ||
                !TryParseDouble(row.NodeInvert ?? row.EndInvert, out double invert))
            {
                continue;
            }

            string name = stations.Count < defaultNames.Length
                ? $"{defaultNames[stations.Count]}({row.NodeId})"
                : row.NodeId;
            stations.Add(new ProfileStationPoint(name, dist, ground, invert, 500.0));
            lastDist = dist;
        }

        if (stations.Count < 2)
        {
            throw new InvalidOperationException("내장 종단 샘플에서 유효 측점을 추출하지 못했습니다.");
        }

        return new ProfileSheetData(
            "demo_sewer_profile_review.xlsx",
            string.IsNullOrWhiteSpace(sheetNameOverride) ? "표준오수관로" : sheetNameOverride,
            "r1",
            stations,
            "m",
            "KVD2002");
    }

        public static IReadOnlyList<ProfileSheetData> LoadEmbeddedMultiSheets()
    {
        ProfileSheetData main = LoadEmbeddedSampleSheet("간선-1");
        var branchStations = new[]
        {
            new ProfileStationPoint("지선-No.0", 0.0, 101.20, 98.40, 400.0),
            new ProfileStationPoint("지선-No.3", 60.0, 100.85, 97.90, 400.0),
            new ProfileStationPoint("지선-No.7", 140.0, 100.30, 97.20, 400.0),
        };
        var branch = new ProfileSheetData("demo_sewer_profile_review.xlsx", "지선-1", "r1", branchStations, "m", "KVD2002");
        return new[] { main, branch };
    }

    public static IReadOnlyList<SpfSample> ToSpfSamples(ProfileSheetData sheet)
    {
        string prov = "XLSX:" + sheet.SheetName;
        return sheet.Stations.Select(s => new SpfSample(s.Distance, s.Invert, prov)).ToList();
    }

    public static IReadOnlyList<MprSheet> ToMprSheets(IReadOnlyList<ProfileSheetData> sheets)
    {
        var list = new List<MprSheet>(sheets.Count);
        foreach (ProfileSheetData sheet in sheets)
        {
            string prov = "XLSX:" + sheet.SheetName;
            var levels = sheet.Stations
                .Select(s => new MprLevel(
                    s.Distance,
                    s.Ground,
                    s.Invert,
                    s.Invert + s.DiameterMm / 1000.0,
                    null,
                    null,
                    prov))
                .ToList();
            list.Add(new MprSheet(sheet.SheetName, "ACTIVE_PROFILE_FORM", sheet.Revision, levels));
        }

        return list;
    }

    public static IReadOnlyList<QpfSample> ToQpfSamples(ProfileSheetData sheet)
    {
        string prov = "XLSX:" + sheet.SheetName;
        return sheet.Stations.Select(s => new QpfSample(s.Distance, s.Invert, prov)).ToList();
    }

    public static IReadOnlyList<XscStation> ToXscStations(ProfileSheetData sheet)
    {
        return sheet.Stations
            .Select(s => new XscStation(s.Name, s.Distance, s.Ground, s.Invert))
            .ToList();
    }

    private static ProfileSheetData? TryParseWorksheet(string wbName, IXLWorksheet ws)
    {
        IXLRange? used = ws.RangeUsed();
        if (used == null)
        {
            return null;
        }

        int firstRow = used.RangeAddress.FirstAddress.RowNumber;
        int lastRow = used.RangeAddress.LastAddress.RowNumber;
        int firstCol = used.RangeAddress.FirstAddress.ColumnNumber;
        int lastCol = used.RangeAddress.LastAddress.ColumnNumber;

        int headerRow = -1;
        int nameCol = -1, distCol = -1, lenCol = -1, groundCol = -1, invertCol = -1, diamCol = -1;
        int serviceCol = -1, materialCol = -1;

        for (int r = firstRow; r <= Math.Min(firstRow + 3, lastRow); r++)
        {
            int nCol = -1, dCol = -1, lCol = -1, gCol = -1, iCol = -1, diaCol = -1;
            int svcCol = -1, matCol = -1;
            for (int c = firstCol; c <= lastCol; c++)
            {
                string hdr = (ws.Cell(r, c).GetFormattedString() ?? string.Empty).Trim().ToLowerInvariant();
                if (hdr.Length == 0) continue;

                if (nCol < 0 && MatchesAny(hdr, NameAliases)) nCol = c;
                if (dCol < 0 && MatchesAny(hdr, DistanceAliases)) dCol = c;
                if (lCol < 0 && MatchesAny(hdr, LengthAliases)) lCol = c;
                if (gCol < 0 && MatchesAny(hdr, GroundAliases)) gCol = c;
                if (iCol < 0 && MatchesAny(hdr, InvertAliases)) iCol = c;
                if (diaCol < 0 && MatchesAny(hdr, DiameterAliases)) diaCol = c;
                if (svcCol < 0 && MatchesAny(hdr, ServiceAliases)) svcCol = c;
                if (matCol < 0 && MatchesAny(hdr, MaterialAliases)) matCol = c;
            }

            if (gCol > 0 && iCol > 0 && (dCol > 0 || lCol > 0))
            {
                headerRow = r;
                nameCol = nCol;
                distCol = dCol;
                lenCol = lCol;
                groundCol = gCol;
                invertCol = iCol;
                diamCol = diaCol;
                serviceCol = svcCol;
                materialCol = matCol;
                break;
            }
        }

        if (headerRow < 0)
        {
            return null;
        }

        var stations = new List<ProfileStationPoint>();
        double cumulative = 0.0;

        for (int r = headerRow + 1; r <= lastRow; r++)
        {
            if (!TryReadCellDouble(ws.Cell(r, groundCol), out double ground) ||
                !TryReadCellDouble(ws.Cell(r, invertCol), out double invert))
            {
                continue;
            }

            double dist;
            if (distCol > 0 && TryReadCellDouble(ws.Cell(r, distCol), out double explicitDist))
            {
                dist = explicitDist;
            }
            else if (lenCol > 0 && TryReadCellDouble(ws.Cell(r, lenCol), out double segLen) && segLen >= 0)
            {
                dist = cumulative;
                cumulative += segLen;
            }
            else
            {
                continue;
            }

            if (stations.Count > 0 && dist <= stations[stations.Count - 1].Distance + 1e-6)
            {
                continue;
            }

            string name = nameCol > 0
                ? (ws.Cell(r, nameCol).GetFormattedString() ?? string.Empty).Trim()
                : string.Empty;
            if (name.Length == 0)
            {
                name = $"St.{stations.Count + 1}";
            }

            double diamMm = 500.0;
            if (diamCol > 0 && TryReadCellDouble(ws.Cell(r, diamCol), out double parsedDiam) && parsedDiam > 0)
            {
                diamMm = parsedDiam < 10.0 ? parsedDiam * 1000.0 : parsedDiam;
            }

            stations.Add(new ProfileStationPoint(name, dist, ground, invert, diamMm));
        }

        if (stations.Count < 2)
        {
            return null;
        }

        PlanPipeService? linkedService = serviceCol > 0
            ? Enumerable.Range(headerRow + 1, lastRow - headerRow)
                .Select(r => ParsePipeService(ws.Cell(r, serviceCol).GetFormattedString()))
                .FirstOrDefault(service => service.HasValue)
            : null;
        linkedService ??= ParsePipeService(ws.Name);

        string? linkedMaterial = materialCol > 0
            ? Enumerable.Range(headerRow + 1, lastRow - headerRow)
                .Select(r => (ws.Cell(r, materialCol).GetFormattedString() ?? string.Empty).Trim())
                .FirstOrDefault(value => value.Length > 0)
            : null;

        return new ProfileSheetData(
            wbName, ws.Name, "r1", stations, "m", "KVD2002",
            LinkedPipeService: linkedService,
            LinkedPipeMaterial: string.IsNullOrWhiteSpace(linkedMaterial) ? null : linkedMaterial);
    }

    private static PlanPipeService? ParsePipeService(string? raw)
    {
        if (raw is null) return null;
        string value = raw.Trim();
        if (value.Length == 0) return null;
        if (ContainsIgnoreCase(value, "우수")
            || ContainsIgnoreCase(value, "storm"))
            return PlanPipeService.StormSewer;
        if (ContainsIgnoreCase(value, "합류")
            || ContainsIgnoreCase(value, "combined"))
            return PlanPipeService.CombinedSewer;
        if (ContainsIgnoreCase(value, "상수")
            || ContainsIgnoreCase(value, "water"))
            return PlanPipeService.WaterSupply;
        if (ContainsIgnoreCase(value, "오수")
            || ContainsIgnoreCase(value, "sanitary"))
            return PlanPipeService.SanitarySewer;
        return null;
    }

    private static bool ContainsIgnoreCase(string? value, string term)
    {
        if (value is null || value.Length == 0) return false;
        return value.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool MatchesAny(string hdr, string[] aliases)
    {
        foreach (string alias in aliases)
        {
            if (hdr.Contains(alias)) return true;
        }

        return false;
    }

    private static bool TryReadCellDouble(IXLCell cell, out double value)
    {
        if (cell.DataType == XLDataType.Number)
        {
            value = cell.GetDouble();
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        return TryParseDouble(cell.GetFormattedString(), out value);
    }

    private static bool TryParseDouble(string? raw, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string cleaned = raw!.Trim().Replace(",", "");
        return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && !double.IsNaN(value)
               && !double.IsInfinity(value);
    }
}

public static class EngineeringProfileBuilder
{
    public static ShowcaseDrawingPlan BuildDrawingPlan(
        ProfileSheetData sheet,
        double horizontalScale = 500.0,
        double verticalScale = 100.0,
        double originX = 0.0,
        double originY = 0.0,
        string? titleOverride = null)
    {
        if (sheet == null) throw new ArgumentNullException(nameof(sheet));
        var stations = sheet.Stations.OrderBy(s => s.Distance).ToArray();
        if (stations.Length < 2)
        {
            throw new ArgumentException("종단 작도에는 최소 2개 이상의 측점이 필요합니다.", nameof(sheet));
        }

        double hDen = horizontalScale > 0 ? horizontalScale : 500.0;
        double vDen = verticalScale > 0 ? verticalScale : 100.0;
        double vex = Math.Max(1.0, Math.Min(hDen / vDen, 20.0));

        double minElev = stations.Min(s => Math.Min(s.Ground, s.Invert));
        double maxElev = stations.Max(s => Math.Max(s.Ground, s.Invert + s.DiameterMm / 1000.0));
        double datum = Math.Floor(minElev) - 2.0;
        double baseDist = stations[0].Distance;
        double spanDist = Math.Max(10.0, stations[stations.Length - 1].Distance - baseDist);

        double MapX(double dist) => originX + (dist - baseDist);
        double MapY(double elev) => originY + (elev - datum) * vex;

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

        for (int i = 0; i < stations.Length - 1; i++)
        {
            ProfileStationPoint a = stations[i];
            ProfileStationPoint b = stations[i + 1];
            double x1 = MapX(a.Distance), x2 = MapX(b.Distance);

            segments.Add(new ShowcaseSegment2D(x1, MapY(a.Ground), x2, MapY(b.Ground), lGround, 2));

            double odA = Math.Max(0.15, a.DiameterMm / 1000.0);
            double odB = Math.Max(0.15, b.DiameterMm / 1000.0);
            short pipeColor = (short)(i % 2 == 0 ? 4 : 3);
            segments.Add(new ShowcaseSegment2D(x1, MapY(a.Invert), x2, MapY(b.Invert), lPipe, pipeColor));
            segments.Add(new ShowcaseSegment2D(x1, MapY(a.Invert + odA), x2, MapY(b.Invert + odB), lPipe, pipeColor));

            double segLen = b.Distance - a.Distance;
            double maxSpacing = a.DiameterMm <= 600.0 ? 75.0 : 100.0;
            if (segLen > maxSpacing)
            {
                badges.Add($"[KDS 61] 구간{i + 1} L={segLen:0.#}m > D{a.DiameterMm:0} 최대간격 {maxSpacing:0}m (보조맨홀 검토)");
            }
        }

        double bandRowH = 6.5;
        double bandTop = originY - 8.0;
        int bandRows = 6;
        double bandBottom = bandTop - bandRowH * bandRows;
        double labelLeft = originX - 42.0;
        double bandRight = originX + spanDist + 24.0;
        string[] bandTitles = { "측점", "지반고(m)", "관저고(m)", "토피고(m)", "구배(%)", "관경(mm)" };

        for (int r = 0; r <= bandRows; r++)
        {
            double y = bandTop - r * bandRowH;
            segments.Add(new ShowcaseSegment2D(labelLeft, y, bandRight, y, lBand, 7));
            if (r < bandRows)
            {
                labels.Add(new ShowcaseLabel2D(
                    originX - 21.0,
                    y - bandRowH * 0.5,
                    bandTitles[r],
                    2.3,
                    lBand,
                    7,
                    Centered: true));
            }
        }

        segments.Add(new ShowcaseSegment2D(labelLeft, bandTop, labelLeft, bandBottom, lBand, 7));
        segments.Add(new ShowcaseSegment2D(originX, bandTop, originX, bandBottom, lBand, 7));
        segments.Add(new ShowcaseSegment2D(bandRight, bandTop, bandRight, bandBottom, lBand, 7));

        double minCover = double.MaxValue;
        for (int i = 0; i < stations.Length; i++)
        {
            ProfileStationPoint st = stations[i];
            double sx = MapX(st.Distance);
            double yG = MapY(st.Ground);
            double yI = MapY(st.Invert);
            double od = Math.Max(0.15, st.DiameterMm / 1000.0);
            double cover = st.Ground - (st.Invert + od);
            minCover = Math.Min(minCover, cover);

            segments.Add(new ShowcaseSegment2D(sx - 1.2, yG, sx - 1.2, yI, lMh, 1));
            segments.Add(new ShowcaseSegment2D(sx + 1.2, yG, sx + 1.2, yI, lMh, 1));
            segments.Add(new ShowcaseSegment2D(sx - 1.2, yI, sx + 1.2, yI, lMh, 1));
            circles.Add(new ShowcaseCircle2D(sx, yG + 1.5, 1.5, lMh, 1));
            segments.Add(new ShowcaseSegment2D(sx, bandTop, sx, bandBottom, lBand, 8));

            double tx = sx + 11.0;
            labels.Add(new ShowcaseLabel2D(tx, bandTop - bandRowH * 0.5, st.Name, 2.1, lBand, 7, Centered: true));
            labels.Add(new ShowcaseLabel2D(tx, bandTop - bandRowH * 1.5, st.Ground.ToString("0.00", CultureInfo.InvariantCulture), 2.1, lBand, 2, Centered: true));
            labels.Add(new ShowcaseLabel2D(tx, bandTop - bandRowH * 2.5, st.Invert.ToString("0.00", CultureInfo.InvariantCulture), 2.1, lBand, 4, Centered: true));
            labels.Add(new ShowcaseLabel2D(tx, bandTop - bandRowH * 3.5, cover.ToString("0.00", CultureInfo.InvariantCulture), 2.1, lBand, cover >= 1.2 ? (short)3 : (short)1, Centered: true));

            if (i + 1 < stations.Length)
            {
                ProfileStationPoint next = stations[i + 1];
                double dLen = Math.Max(1e-6, next.Distance - st.Distance);
                double slopePct = (next.Invert - st.Invert) / dLen * 100.0;
                double midX = 0.5 * (sx + MapX(next.Distance));
                labels.Add(new ShowcaseLabel2D(midX, bandTop - bandRowH * 4.5, slopePct.ToString("0.00", CultureInfo.InvariantCulture) + "%", 2.1, lBand, 3, Centered: true));
                labels.Add(new ShowcaseLabel2D(midX, bandTop - bandRowH * 5.5, "D" + st.DiameterMm.ToString("0", CultureInfo.InvariantCulture), 2.1, lBand, 7, Centered: true));
            }
        }

        badges.Add(minCover >= 1.2
            ? $"[KDS 61] 최소토피 {minCover:0.00}m >= 1.20m PASS"
            : $"[KDS 61] 최소토피 {minCover:0.00}m < 1.20m FAIL");

        string title = string.IsNullOrWhiteSpace(titleOverride)
            ? $"{sheet.SheetName} — 종단면도 (H=1:{hDen:0} · V=1:{vDen:0} · V/H={vex:0.#}x) | {string.Join(" · ", badges)}"
            : titleOverride!;
        double topY = MapY(maxElev) + 12.0;
        labels.Add(new ShowcaseLabel2D(labelLeft, topY, title, 3.4, lBadge, 7));

        string summary = $"{sheet.SheetName} 측점 {stations.Length}개 · 연장 {spanDist:0.#}m · V/H={vex:0.#}x · {string.Join(" | ", badges)}";
        return new ShowcaseDrawingPlan(sheet.SheetName, summary, segments, circles, labels, artifacts, badges);
    }
}
