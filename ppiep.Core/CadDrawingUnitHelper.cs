namespace ppiep.Core;

public sealed record DrawingUnitAdvisory(
    string RawUnit,
    string ShortUnit,
    string BadgeText,
    string DetailHint,
    bool IsMillimeterNote);

public static class CadDrawingUnitHelper
{
    public static DrawingUnitAdvisory Describe(string? insunitsName)
    {
        string raw = (insunitsName ?? string.Empty).Trim();
        switch (raw)
        {
            case "Meters":
                return new DrawingUnitAdvisory(raw, "m", "도면 단위: m",
                    "도면 INSUNITS가 m(미터)로 설정되어 있습니다.", false);
            case "Millimeters":
                return new DrawingUnitAdvisory(raw, "mm", "도면 INSUNITS: mm",
                    "도면 INSUNITS가 mm입니다. 좌표가 m(1단위=1m)인 한국 토목 도면이면 기존 1단위=1m 기준으로 그대로 작도됩니다.",
                    true);
            case "Centimeters":
                return new DrawingUnitAdvisory(raw, "cm", "도면 INSUNITS: cm",
                    "도면 INSUNITS가 cm입니다. 작도 전 도면 좌표 단위를 확인하세요.", false);
            case "":
            case "Undefined":
                return new DrawingUnitAdvisory(raw, "미지정", "도면 단위: 미지정(m 기준)",
                    "도면 INSUNITS가 미지정 상태이며 1단위=1m 기준으로 동작합니다.", false);
            default:
                return new DrawingUnitAdvisory(raw, raw, $"도면 INSUNITS: {raw}",
                    "도면 INSUNITS가 미터법이 아닙니다. 작도 전 도면 좌표 단위를 확인하세요.", false);
        }
    }

        public static string AppendUnitNote(string baseLabel, string? insunitsName)
    {
        string label = baseLabel ?? string.Empty;
        if (label.Contains("도면 ")) return label;
        return $"{label}  |  {Describe(insunitsName).BadgeText}";
    }
}
