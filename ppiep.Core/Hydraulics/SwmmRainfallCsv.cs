using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using PPAP.Swmm;

namespace ppiep.Core;

public sealed record SwmmRainGage(string Id, string Format, string Unit, int IntervalSeconds, DateTime Start, DateTime End);
public sealed record SwmmRainfallImport(string InputText, int RecordCount, double Depth, string DepthUnit);

public static class SwmmRainfallCsv
{
    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private const string StampFormat = "yyyy-MM-dd HH:mm:ss";
    private const int FileLimit = InpDocument.MaxChars;

    public static IReadOnlyList<SwmmRainGage> ListGages(string source) => ListGages(new InpDocument(source));

    public static string ReadModel(string path) => PpapSwmmPipeline.ReadInputText(path);

    public static string ReadCsv(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > FileLimit) throw new InvalidDataException("강우 CSV는 8 MiB까지 열 수 있습니다.");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true), false);
        return reader.ReadToEnd();
    }

    public static string MakeTemplate(SwmmRainGage gauge)
    {
        int count = RecordCount(gauge);
        var csv = new StringBuilder();
        csv.Append("timestamp,").Append(gauge.Unit).Append("\r\n");
        for (int index = 0; index < count; index++)
            csv.Append(Stamp(gauge, index).ToString(StampFormat, Invariant)).Append(",\r\n");
        return csv.ToString();
    }

    public static SwmmRainfallImport Import(string source, string gaugeId, string csv)
    {
        if (csv.Length > FileLimit) throw new InvalidDataException("강우 CSV는 8 MiB까지 열 수 있습니다.");
        var input = new InpDocument(source);
        var gauge = ListGages(input).SingleOrDefault(item => NameComparer.Equals(item.Id, gaugeId))
            ?? throw new InvalidDataException("INP에서 우량계를 찾지 못했습니다.");
        var gaugeRows = input.Rows("RAINGAGES");
        var gaugeRow = gaugeRows.Single(row => NameComparer.Equals(row[0], gauge.Id));
        string? oldSeries = NameComparer.Equals(gaugeRow[4], "TIMESERIES") ? gaugeRow[5] : null;
        bool shared = oldSeries != null && (gaugeRows.Any(row => !NameComparer.Equals(row[0], gauge.Id)
                && NameComparer.Equals(row[4], "TIMESERIES") && NameComparer.Equals(row[5], oldSeries))
            || input.Rows("INFLOWS").Any(row => row.Length > 2 && NameComparer.Equals(row[2], oldSeries)));

        var occupied = new HashSet<string>(input.Rows("TIMESERIES").Select(row => row[0]), NameComparer);
        foreach (var row in gaugeRows.Where(row => NameComparer.Equals(row[4], "TIMESERIES")))
            occupied.Add(row[5]);
        foreach (var row in input.Rows("INFLOWS").Where(row => row.Length > 2))
            occupied.Add(row[2]);
        string id = oldSeries != null && !shared ? oldSeries : "PPIEP_RAIN_1";
        if (oldSeries == null || shared)
        {
            for (int suffix = 2; occupied.Contains(id); suffix++)
                id = "PPIEP_RAIN_" + suffix.ToString(Invariant);
        }

        using var reader = new StringReader(csv.TrimStart('\uFEFF'));
        var header = Fields(reader.ReadLine(), 1);
        if (!NameComparer.Equals(header[0], "timestamp") || !NameComparer.Equals(header[1], gauge.Unit))
            throw new InvalidDataException($"CSV 첫 행은 timestamp,{gauge.Unit} 이어야 합니다.");

        int count = RecordCount(gauge);
        double depth = 0;
        double previous = 0;
        var imported = new List<string>(count + 1);
        string csvHash = SwmmCliRunner.Sha256Bytes(Encoding.UTF8.GetBytes(csv));
        imported.Add($"; PPiep rainfall CSV SHA-256 {csvHash}; gauge {gauge.Id}; unit {gauge.Unit}");
        for (int index = 0; index < count; index++)
        {
            int rowNumber = index + 2;
            var fields = Fields(reader.ReadLine(), rowNumber);
            var expected = Stamp(gauge, index);
            if (!DateTime.TryParseExact(fields[0], new[] { StampFormat, "yyyy-MM-dd HH:mm" }, Invariant,
                    DateTimeStyles.None, out var stamp) || stamp != expected)
                throw new InvalidDataException($"CSV {rowNumber}행 시각은 {expected.ToString(StampFormat, Invariant)}이어야 합니다.");
            if (!double.TryParse(fields[1], NumberStyles.Float, Invariant, out double value)
                || double.IsNaN(value) || double.IsInfinity(value) || value < 0
                || double.IsInfinity(value * (3600.0 / gauge.IntervalSeconds)))
                throw new InvalidDataException($"CSV {rowNumber}행 강우값을 0 이상의 숫자로 입력하세요. 소수점은 점(.)을 사용합니다.");

            if (index < count - 1)
                depth += gauge.Format switch
                {
                    "INTENSITY" => value * (gauge.IntervalSeconds / 3600.0),
                    "CUMULATIVE" when value >= previous => value - previous,
                    _ => value,
                };
            if (double.IsInfinity(depth)) throw new InvalidDataException("해석 구간 총강우량이 계산 범위를 초과했습니다.");
            previous = value;
            imported.Add($"{id} {stamp.ToString("MM/dd/yyyy HH:mm:ss", Invariant)} {value.ToString("R", Invariant)}");
        }
        if (reader.ReadLine() != null) throw new InvalidDataException("CSV에 해석 종료 뒤의 행 또는 빈 행이 있습니다.");

        string result = SetSeries(source, gaugeRow, id, shared ? null : oldSeries, imported);
        new InpDocument(result).ValidateForRun();
        return new SwmmRainfallImport(result, count, depth, gauge.Unit.Split('/')[0]);
    }

    private static IReadOnlyList<SwmmRainGage> ListGages(InpDocument input)
    {
        var options = input.Rows("OPTIONS").Where(row => row.Length == 2)
            .ToLookup(row => row[0], row => row[1], NameComparer);
        string Option(string key)
        {
            var values = options[key].ToArray();
            if (values.Length != 1) throw new InvalidDataException($"INP의 {key} 설정이 없거나 중복됩니다.");
            return values[0];
        }
        var rows = input.Rows("RAINGAGES");
        if (rows.Length == 0) return Array.Empty<SwmmRainGage>();
        string depthUnit = Option("FLOW_UNITS").ToUpperInvariant() switch
        {
            "CMS" or "LPS" or "MLD" => "mm",
            "CFS" or "GPM" or "MGD" => "in",
            _ => throw new InvalidDataException("INP 유량 단위를 확인하세요."),
        };
        var start = InpDocument.ParseDateTime(Option("START_DATE"), Option("START_TIME"));
        var end = InpDocument.ParseDateTime(Option("END_DATE"), Option("END_TIME"));
        var gages = new List<SwmmRainGage>();
        var ids = new HashSet<string>(NameComparer);
        foreach (var row in rows)
        {
            if (row.Length < 6 || !InpDocument.ValidId(row[0]) || !ids.Add(row[0]) ||
                !(row.Length == 6 && NameComparer.Equals(row[4], "TIMESERIES") && InpDocument.ValidId(row[5])
                    || NameComparer.Equals(row[4], "FILE")))
                throw new InvalidDataException("INP 우량계 이름, 자료원 또는 시계열 연결을 확인하세요.");
            string format = row[1].ToUpperInvariant();
            if (format is not ("INTENSITY" or "VOLUME" or "CUMULATIVE"))
                throw new InvalidDataException($"우량계 {row[0]}의 강우 형식을 확인하세요.");
            int seconds = InpDocument.RainIntervalSeconds(row[2]);
            gages.Add(new SwmmRainGage(row[0], format, format == "INTENSITY" ? depthUnit + "/h" : depthUnit, seconds, start, end));
        }
        return gages;
    }

    private static DateTime Stamp(SwmmRainGage gauge, int index) => gauge.Start.AddSeconds((long)index * gauge.IntervalSeconds);

    private static int RecordCount(SwmmRainGage gauge)
    {
        double intervals = (gauge.End - gauge.Start).TotalSeconds / gauge.IntervalSeconds;
        if (intervals < 1 || intervals >= InpDocument.MaxRows || intervals != Math.Floor(intervals))
            throw new InvalidDataException("해석 시작부터 종료까지 우량계 관측 간격으로 정확히 나뉘어야 합니다.");
        return (int)intervals + 1;
    }

    private static string[] Fields(string? line, int number)
    {
        var fields = line != null && line.Length <= 250 ? line.Split(',') : Array.Empty<string>();
        if (fields.Length != 2) throw new InvalidDataException($"CSV {number}행에 시각과 강우값이 필요합니다.");
        for (int index = 0; index < fields.Length; index++)
        {
            string value = fields[index].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
                value = value.Substring(1, value.Length - 2).Trim();
            if (value.IndexOf('"') >= 0)
                throw new InvalidDataException($"CSV {number}행에 잘못된 따옴표가 있습니다.");
            fields[index] = value;
        }
        return fields;
    }

    private static string SetSeries(string source, string[] gauge, string id, string? remove,
        IReadOnlyList<string> imported)
    {
        string newline = source.Contains("\r\n") ? "\r\n" : source.Contains("\n") ? "\n" : "\r";
        var edited = new List<string>();
        string section = "";
        bool hasSeries = false;
        foreach (string line in Regex.Split(source, @"\r\n|\n|\r"))
        {
            string body = line.Split(';')[0].Trim();
            if (body.StartsWith("[", StringComparison.Ordinal))
            {
                section = body.ToUpperInvariant();
                edited.Add(line);
                if (section == "[TIMESERIES]")
                {
                    hasSeries = true;
                    edited.AddRange(imported);
                }
                continue;
            }
            string key = body.Split(new[] { ' ', '\t' }, 2)[0];
            if (section == "[TIMESERIES]" && NameComparer.Equals(key, remove)) continue;
            if (section == "[RAINGAGES]" && NameComparer.Equals(key, gauge[0]))
            {
                int comment = line.IndexOf(';');
                edited.Add(string.Join(" ", gauge.Take(4)) + " TIMESERIES " + id +
                    (comment >= 0 ? " " + line.Substring(comment) : ""));
                continue;
            }
            edited.Add(line);
        }
        if (!hasSeries)
        {
            edited.Add("[TIMESERIES]");
            edited.AddRange(imported);
        }
        return string.Join(newline, edited);
    }
}
