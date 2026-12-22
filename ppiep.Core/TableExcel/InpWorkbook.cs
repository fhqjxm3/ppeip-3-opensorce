using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed class InpWorkbook
{
    public sealed record Conduit(LinkRecord Link, double Length, double Roughness,
        double? InletOffset, double? OutletOffset, string Shape, string ShapeParameters,
        double? InitialFlow, double? MaximumFlow);

    private readonly IReadOnlyList<Conduit> _conduits;
    private readonly IReadOnlyList<string> _unexaminedSections;
    private readonly string _offsetConvention;
    private readonly string _flowUnits;

    public string SourceSha256 => Topology.SourceSha256;
    internal SwmmNetworkSnapshot Topology { get; }
    internal IReadOnlyDictionary<string, double> NodeInverts { get; }
        public IReadOnlyDictionary<string, double> NodeInvertMap => NodeInverts;
    public string Routing { get; }
    public int ConduitCount => _conduits.Count;
    public IReadOnlyList<Conduit> Conduits => _conduits;
    public string OffsetConvention => _offsetConvention;
    public string LengthUnit => _flowUnits is "CFS" or "GPM" or "MGD" ? "ft" : "m";
    public static IReadOnlyList<string> RoutingOptions { get; } =
        Array.AsReadOnly(new[] { "STEADY", "KINWAVE", "DYNWAVE", "NONE" });

    private InpWorkbook(SwmmNetworkSnapshot topology, string routing, string offsets, string units,
        IReadOnlyList<Conduit> conduits, IReadOnlyList<string> unexaminedSections, Dictionary<string, double> nodeInverts)
    {
        Topology = topology;
        Routing = routing;
        _offsetConvention = offsets;
        _flowUnits = units;
        _conduits = Array.AsReadOnly(conduits.ToArray());
        _unexaminedSections = unexaminedSections;
        NodeInverts = new System.Collections.ObjectModel.ReadOnlyDictionary<string, double>(nodeInverts);
    }

    public static InpWorkbook Parse(byte[] bytes)
    {
        var snapshot = SwmmSnapshotParser.Parse(bytes, "G338-INP");
        string[] lines = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')
            .Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        var sections = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "FLOW_UNITS", "FLOW_ROUTING", "LINK_OFFSETS" };
        var nodeInverts = new Dictionary<string, double>(StringComparer.Ordinal);
        string section = "";
        for (int i = 0; i < lines.Length; i++)
        {
            string content = WithoutComment(lines[i]);
            if (content.StartsWith("[", StringComparison.Ordinal) && content.EndsWith("]", StringComparison.Ordinal))
            {
                section = content.Substring(1, content.Length - 2).Trim().ToUpperInvariant();
                continue;
            }
            if (content.Length == 0)
                continue;
            string[] fields = Fields(content);
            if (SwmmSnapshotParser.IsNodeSection(section) && fields.Length > 1 &&
                double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double invert) &&
                !double.IsNaN(invert) && !double.IsInfinity(invert))
                nodeInverts.Add(fields[0], invert);
            if (section == "OPTIONS" && usedOptions.Contains(fields[0]))
            {
                if (fields.Length != 2 || options.ContainsKey(fields[0]))
                    throw new ArgumentException($"{i + 1}행의 {fields[0]} 설정을 확인하세요.");
                options.Add(fields[0], fields[1].ToUpperInvariant());
            }
            if (section == "XSECTIONS")
            {
                if (fields.Length < 3 || sections.ContainsKey(fields[0]))
                    throw new ArgumentException($"{i + 1}행의 단면 정의를 확인하세요.");
                sections.Add(fields[0], fields);
            }
        }

        string units = Option("FLOW_UNITS", "CFS", new[] { "CFS", "GPM", "MGD", "CMS", "LPS", "MLD" });
        string routing = Option("FLOW_ROUTING", "DYNWAVE", RoutingOptions);
        string offsets = Option("LINK_OFFSETS", "DEPTH", new[] { "DEPTH", "ELEVATION" });
        var conduits = new List<Conduit>();
        foreach (var link in snapshot.Conduits)
        {
            string[] fields = Fields(WithoutComment(lines[link.SourceLine - 1]));
            if (fields.Length < 7)
                throw new ArgumentException($"{link.Id} 관거의 길이, 조도 또는 양쪽 오프셋이 누락됐습니다.");
            double length = Number(fields[3], link.Id, "길이");
            double roughness = Number(fields[4], link.Id, "조도");
            if (length <= 0 || roughness <= 0)
                throw new ArgumentException($"{link.Id} 관거의 길이와 조도는 0보다 커야 합니다.");
            if (!sections.TryGetValue(link.Id, out var crossSection))
                throw new ArgumentException($"{link.Id} 관거의 단면 정의가 누락됐습니다.");

            conduits.Add(new Conduit(link, length, roughness,
                Offset(fields[5], link.Id), Offset(fields[6], link.Id),
                crossSection[1], string.Join(" ", crossSection.Skip(2)),
                fields.Length >= 8 ? Number(fields[7], link.Id, "초기 유량") : null,
                fields.Length >= 9 ? Number(fields[8], link.Id, "최대 유량") : null));
        }

        if (conduits.Count == 0)
            throw new ArgumentException("INP 파일에 내보낼 관거가 없습니다.");

        var unexamined = SwmmSnapshotParser.UnexaminedSections(bytes)
            .Where(name => name != "OPTIONS" && name != "XSECTIONS").ToArray();
        return new InpWorkbook(snapshot, routing, offsets, units, conduits, unexamined, nodeInverts);

        string Option(string name, string fallback, IEnumerable<string> accepted)
        {
            string value = options.TryGetValue(name, out var raw) ? raw : fallback;
            if (!accepted.Contains(value))
                throw new ArgumentException($"{name} 설정값 {value}을(를) 확인하세요.");
            return value;
        }

        double? Offset(string value, string id) =>
            offsets == "ELEVATION" && value == "*" ? null : Number(value, id, "오프셋");
    }

    public void SaveNew(string targetPath, string requestedRouting)
    {
        if (!RoutingOptions.Contains(requestedRouting))
            throw new ArgumentException("요청 라우팅을 확인하세요.", nameof(requestedRouting));
        string target = Path.GetFullPath(targetPath);
        if (!string.Equals(Path.GetExtension(target), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("저장할 파일의 확장자는 .xlsx여야 합니다.", nameof(targetPath));

        using var workbook = new XLWorkbook();
        var inputs = workbook.AddWorksheet("관거 입력");
        string[] headers = { "관거", "유입 노드", "유출 노드", "길이", "길이 단위", "Manning n",
            "유입 오프셋", "유출 오프셋", "단면 형태", "단면 원본 매개변수", "초기 유량", "최대 유량", "해석 결과" };
        for (int col = 0; col < headers.Length; col++)
            inputs.Cell(1, col + 1).Value = headers[col];
        string lengthUnit = LengthUnit;
        for (int i = 0; i < _conduits.Count; i++)
        {
            var c = _conduits[i];
            var row = inputs.Row(i + 2);
            row.Cell(1).Value = c.Link.Id;
            row.Cell(2).Value = c.Link.FromNode;
            row.Cell(3).Value = c.Link.ToNode;
            row.Cell(4).Value = c.Length;
            row.Cell(5).Value = lengthUnit;
            row.Cell(6).Value = c.Roughness;
            row.Cell(7).Value = c.InletOffset is double inlet ? (XLCellValue)inlet : "*";
            row.Cell(8).Value = c.OutletOffset is double outlet ? (XLCellValue)outlet : "*";
            row.Cell(9).Value = c.Shape;
            row.Cell(10).Value = c.ShapeParameters;
            if (c.InitialFlow is double initial) row.Cell(11).Value = initial;
            if (c.MaximumFlow is double maximum) row.Cell(12).Value = maximum;
            row.Cell(13).Value = "결과 파일 미제공";
        }
        inputs.Row(1).Style.Font.Bold = true;
        inputs.SheetView.FreezeRows(1);
        inputs.Columns(1, headers.Length).Width = 18;
        inputs.Column(10).Width = 42;

        var info = workbook.AddWorksheet("모델 정보");
        (string Key, string Value)[] notes = {
            ("원본 INP SHA-256", SourceSha256), ("유량 단위", _flowUnits),
            ("원본 라우팅", Routing), ("요청 라우팅", requestedRouting),
            ("오프셋 기준", _offsetConvention),
            ("라우팅 비교", requestedRouting == Routing ? "일치" : "다름 · 원본 설정 유지"),
            ("관거 표에 미포함된 구간", string.Join(", ", _unexaminedSections)) };
        for (int i = 0; i < notes.Length; i++)
        {
            info.Cell(i + 1, 1).Value = notes[i].Key;
            info.Cell(i + 1, 2).Value = notes[i].Value;
        }
        info.Column(1).Width = 32;
        info.Column(2).Width = 76;

        string staged = Path.Combine(Path.GetDirectoryName(target)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            ExcelTableDefaults.ApplyCenterAlignment(workbook);
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                workbook.SaveAs(stream);
            File.Move(staged, target);
        }
        finally
        {
            if (File.Exists(staged))
                File.Delete(staged);
        }
    }

    private static string WithoutComment(string line)
    {
        int comment = line.IndexOf(';');
        return (comment >= 0 ? line.Substring(0, comment) : line).Trim();
    }

    private static string[] Fields(string line) =>
        line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static double Number(string text, string id, string field)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || double.IsNaN(value) || double.IsInfinity(value))
            throw new ArgumentException($"{id} 관거의 {field} 값 {text}을(를) 확인하세요.");

        return value;
    }
}
