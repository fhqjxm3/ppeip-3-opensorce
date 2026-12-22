using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public sealed record ConduitHydraulicData(string LinkId, string SourceRevision, string Datum,
    double? Length, double? Roughness, double? InletOffset, double? OutletOffset, double? Width, double? Height,
    string? StartNode = null, string? EndNode = null, string? SourceKey = null, string? PublishedLinkId = null)
{
    public const string App = "PPIEP_SWMM_CONDUIT";
    public const string Schema = "ppiep.swmm.conduit.v1";
    private const string ExtendedSchema = "ppiep.swmm.conduit.v2";
    private const string PublishSchema = "ppiep.swmm.conduit.v3";
    public bool ChangesTopology => StartNode != null || EndNode != null;

    public static string PathKey(string path) =>
        SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));

    public void RequireSourcePath(string path)
    {
        if (SourceKey != null && SourceKey != PathKey(path))
            throw new InvalidOperationException("도면 변경값이 연결된 INP를 선택하세요.");
    }

    public SpeField[] Write()
    {
        Validate();
        bool extended = ChangesTopology || SourceKey != null;
        bool rename = PublishedLinkId != null;
        var fields = new[]
        {
            new SpeField(1001, App, "APP"), Text(rename ? PublishSchema : extended ? ExtendedSchema : Schema), Text(LinkId),
            Text(SourceRevision), Text(Datum.Length == 0 ? "-" : Datum),
            Number(Length), Number(Roughness), Number(InletOffset), Number(OutletOffset), Number(Width), Number(Height)
        };
        if (extended || rename)
            fields = fields.Concat(new[] { Text(StartNode ?? "*"), Text(EndNode ?? "*"), Text(SourceKey ?? "*") }).ToArray();
        return rename ? fields.Concat(new[] { Text(PublishedLinkId!) }).ToArray() : fields;
    }

    public static ConduitHydraulicData? Read(IReadOnlyList<SpeField> fields)
    {
        if (fields.Count == 0) return null;
        bool rename = fields.Count == 15 && ReadText(1) == PublishSchema;
        bool extended = rename || (fields.Count == 14 && ReadText(1) == ExtendedSchema);
        if (fields[0].Code != 1001 || fields[0].Value != App ||
            (!extended && (fields.Count != 11 || ReadText(1) != Schema)))
            throw new ArgumentException("저장된 관로 수리 속성의 형식을 확인할 수 없습니다.");
        string? Optional(int index) => ReadText(index) == "*" ? null : ReadText(index);
        string datum = ReadText(4);
        var data = new ConduitHydraulicData(ReadText(2), ReadText(3), datum == "-" ? "" : datum,
            ReadNumber(5), ReadNumber(6), ReadNumber(7), ReadNumber(8), ReadNumber(9), ReadNumber(10),
            extended ? Optional(11) : null, extended ? Optional(12) : null, extended ? Optional(13) : null,
            rename ? ReadText(14) : null);
        data.Validate();
        return data;

        string ReadText(int i) => fields[i].Code == 1000 ? fields[i].Value :
            throw new ArgumentException("관로 수리 속성의 데이터 형식이 바뀌었습니다.");
        double? ReadNumber(int i)
        {
            var f = fields[i];
            if (f.Code == 1000 && f.Value == "*") return null;
            if (f.Code == 1040 && double.TryParse(f.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                return value;
            throw new ArgumentException("저장된 관로 수리 속성에서 숫자를 읽을 수 없습니다.");
        }
    }

    public InpWorkbook.Conduit Apply(InpWorkbook.Conduit original, string sourceRevision, IReadOnlyDictionary<string, double> nodeInverts)
    {
        Validate();
        if (LinkId != original.Link.Id || SourceRevision != sourceRevision)
            throw new InvalidOperationException("저장된 관로 변경값이 이 관로 또는 INP 버전과 일치하지 않습니다.");

        string dimensions = original.ShapeParameters;
        if (Width.HasValue || Height.HasValue)
        {
            var values = dimensions.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            bool circular = original.Shape == "CIRCULAR";
            bool rectangular = original.Shape == "RECT_CLOSED" || original.Shape == "TRAPEZOIDAL";
            if ((circular && (Height.HasValue || values.Length < 1)) ||
                (rectangular && values.Length < 2) || (!circular && !rectangular))
                throw new ArgumentException("저장된 단면 변경값의 형상을 확인하세요.");
            if (circular && Width.HasValue) values[0] = Format(Width.Value);
            if (rectangular)
            {
                if (Height.HasValue) values[0] = Format(Height.Value);
                if (Width.HasValue) values[1] = Format(Width.Value);
            }
            dimensions = string.Join(" ", values);
        }

        return original with
        {
            Length = Length ?? original.Length, Roughness = Roughness ?? original.Roughness,
            InletOffset = InletOffset ?? original.InletOffset, OutletOffset = OutletOffset ?? original.OutletOffset,
            ShapeParameters = dimensions,
            Link = ApplyTopology(original.Link, sourceRevision, nodeInverts.ContainsKey),
        };
    }

    internal LinkRecord ApplyTopology(LinkRecord original, string sourceRevision, Func<string, bool> hasNode)
    {
        Validate();
        if (LinkId != original.Id || SourceRevision != sourceRevision || original.Section != "CONDUITS")
            throw new InvalidOperationException("저장된 관로 변경값이 이 관로 또는 INP 버전과 일치하지 않습니다.");
        string start = StartNode ?? original.FromNode;
        string end = EndNode ?? original.ToNode;
        if (ChangesTopology && ((StartNode != null && !hasNode(start)) ||
            (EndNode != null && !hasNode(end)) || start == end))
            throw new InvalidOperationException("저장된 관로의 연결 절점을 확인하세요.");
        return original with { FromNode = start, ToNode = end };
    }

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(LinkId) || LinkId.Any(char.IsWhiteSpace) || !ValidText(LinkId) ||
            (PublishedLinkId != null && !ValidPublishedId(PublishedLinkId)) ||
            !IsDigest(SourceRevision) || (SourceKey != null && !IsDigest(SourceKey)) ||
            (StartNode != null && (!ValidNode(StartNode) || !InletOffset.HasValue)) ||
            (EndNode != null && (!ValidNode(EndNode) || !OutletOffset.HasValue)) ||
            !ValidText(Datum) || Datum == "-" ||
            ((InletOffset.HasValue || OutletOffset.HasValue) && string.IsNullOrWhiteSpace(Datum)) ||
            (Length.HasValue && !(Length > 0)) || (Roughness.HasValue && (!(Roughness > 0) || Roughness > 1)) ||
            (Width.HasValue && !(Width > 0)) || (Height.HasValue && !(Height > 0)) ||
            new[] { Length, Roughness, InletOffset, OutletOffset, Width, Height }
                .Any(value => value.HasValue && !ConduitEditEngine.Finite(value.Value)))
            throw new ArgumentException("저장할 관로 수리 속성의 값, 기준면 또는 INP 버전을 확인하세요.");
    }

    internal static bool ValidPublishedId(string value) =>
        ValidNode(value) && !value.Contains(";") && !value.Contains("\"") && !value.StartsWith("[", StringComparison.Ordinal) &&
        !value.Equals("ALL", StringComparison.OrdinalIgnoreCase) && !value.Equals("NONE", StringComparison.OrdinalIgnoreCase);

    private static bool IsDigest(string value) => value.Length == 64 && value.All(c => "0123456789abcdef".Contains(c));
    private static bool ValidNode(string value) => value != "*" && !string.IsNullOrWhiteSpace(value) &&
        !value.Any(char.IsWhiteSpace) && ValidText(value);
    private static bool ValidText(string text) => Encoding.UTF8.GetByteCount(text) <= 255 && !text.Any(char.IsControl);
    private static SpeField Text(string text) => new SpeField(1000, text, "HYDRAULIC");
    private static SpeField Number(double? value) => value.HasValue
        ? new SpeField(1040, Format(value.Value), "HYDRAULIC", "REAL") : Text("*");
    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
