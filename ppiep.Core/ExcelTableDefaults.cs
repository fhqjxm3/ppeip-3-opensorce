using ClosedXML.Excel;

namespace ppiep.Core;

public static class ExcelTableDefaults
{
    public static void ApplyCenterAlignment(IXLWorksheet worksheet)
    {
        var used = worksheet?.RangeUsed();
        if (used == null) return;
        used.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        used.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    }

    public static void ApplyCenterAlignment(XLWorkbook workbook)
    {
        if (workbook == null) return;
        foreach (var ws in workbook.Worksheets)
            ApplyCenterAlignment(ws);
    }
}
