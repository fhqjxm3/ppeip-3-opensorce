using ppiep.Core;
using ZwDb = ZwSoft.ZwCAD.DatabaseServices;

namespace ppiep.Cad.ZWCAD;

internal static class CadTextStyle
{
    private const string KoreanDemoStyle = "PPIEP_KR_DEMO";

        public static ZwDb.ObjectId? Resolve(ZwDb.Transaction tr, ZwDb.Database db, bool ensureKoreanFallback = false)
    {
        var setting = DemoTextStyle.Load();
        var st = (ZwDb.TextStyleTable)tr.GetObject(db.TextStyleTableId, ZwDb.OpenMode.ForRead);
        if (setting.IsActive)
        {
            if (st.Has(setting.StyleName)) return st[setting.StyleName];
            if (!st.IsWriteEnabled) st.UpgradeOpen();
            var rec = new ZwDb.TextStyleTableRecord { Name = setting.StyleName };
            if (!string.IsNullOrWhiteSpace(setting.FontFile)) rec.FileName = setting.FontFile;
            var id = st.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
            return id;
        }

        if (!ensureKoreanFallback) return null;

        var cur = (ZwDb.TextStyleTableRecord)tr.GetObject(db.Textstyle, ZwDb.OpenMode.ForRead);
        string curFont = cur.FileName ?? "";
        if (curFont.EndsWith(".ttf", System.StringComparison.OrdinalIgnoreCase) ||
            curFont.EndsWith(".ttc", System.StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(cur.BigFontFileName))
        {
            return null;
        }

        if (st.Has(KoreanDemoStyle)) return st[KoreanDemoStyle];

        if (!st.IsWriteEnabled) st.UpgradeOpen();
        var kr = new ZwDb.TextStyleTableRecord
        {
            Name = KoreanDemoStyle,
            FileName = "malgun.ttf",
        };
        try
        {
            kr.Font = new ZwSoft.ZwCAD.GraphicsInterface.FontDescriptor("Malgun Gothic", false, false, 129, 34);
        }
        catch
        {
        }
        var krId = st.Add(kr);
        tr.AddNewlyCreatedDBObject(kr, true);
        return krId;
    }
}