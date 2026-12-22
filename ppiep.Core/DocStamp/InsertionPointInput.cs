using System.Globalization;

namespace DocStamp.Core;

public enum InsertionPointInputStatus
{
        Empty,
        Valid,
        Partial,
        NotNumeric,
}

public static class InsertionPointInput
{
    public static InsertionPointInputStatus Evaluate(string? xText, string? yText, out double x, out double y)
    {
        x = 0;
        y = 0;
        string xs = (xText ?? string.Empty).Trim();
        string ys = (yText ?? string.Empty).Trim();
        if (xs.Length == 0 && ys.Length == 0) return InsertionPointInputStatus.Empty;
        if (xs.Length == 0 || ys.Length == 0) return InsertionPointInputStatus.Partial;
        if (!double.TryParse(xs, NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return InsertionPointInputStatus.NotNumeric;
        if (!double.TryParse(ys, NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return InsertionPointInputStatus.NotNumeric;
        return InsertionPointInputStatus.Valid;
    }

        public static string Describe(InsertionPointInputStatus status, string? xText, string? yText)
    {
        string xs = (xText ?? string.Empty).Trim();
        string ys = (yText ?? string.Empty).Trim();
        return status switch
        {
            InsertionPointInputStatus.Partial =>
                $"삽입점 X/Y는 한 쌍으로 입력하세요 — {(xs.Length == 0 ? "X" : "Y")} 값이 비었습니다. (둘 다 비우면 도면에서 클릭)",
            InsertionPointInputStatus.NotNumeric =>
                "삽입점 X/Y는 숫자여야 합니다 — 입력을 확인하세요. (둘 다 비우면 도면에서 클릭)",
            _ => string.Empty,
        };
    }
}
