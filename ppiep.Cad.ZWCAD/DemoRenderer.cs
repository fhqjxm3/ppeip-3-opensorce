using System;
using System.Collections.Generic;
using System.Globalization;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwDoc = ZwSoft.ZwCAD.ApplicationServices.Document;
using ZwDb = ZwSoft.ZwCAD.DatabaseServices;
using ZwGeo = ZwSoft.ZwCAD.Geometry;

namespace ppiep.Cad.ZWCAD;

public static class DemoRenderer
{
        public enum DrawingKind
    {
        Pipe, Tank, Symbol, Topology, Section, Profile, Volume, Surface, Station, Generic
    }

    private const string MetaLayer = "PPIEP_META";

    public static DrawingKind KindOf(string featureKey)
    {
        switch (featureKey)
        {
            case "netpipe": case "netjunction": case "netreservoir":
                return DrawingKind.Pipe;
            case "nettank": return DrawingKind.Tank;
            case "netpump": case "netvalve": return DrawingKind.Symbol;
            case "netmodelbuilder": case "topologygraph": case "netinpdrawing":
            case "netbrowser": case "conduitedit": case "netinpmaker": case "fastsim":
                return DrawingKind.Topology;
            case "horizontalsection": case "verticalsection": case "sectiongen":
            case "earthworksection": case "surfacesection": case "vwsection":
                return DrawingKind.Section;
            case "elevprofile": case "profileview": case "profileviewsync":
            case "sectionview": case "sectionviewstation": case "vwelevline":
            case "groundel":
                return DrawingKind.Profile;
            case "cutfillvolume": case "fillvolume": case "cutvolume":
                return DrawingKind.Volume;
            case "surfacemeshconvert": case "surfaceslopemark":
                return DrawingKind.Surface;
            case "stationgoogleupdate": case "stationupdatecross":
            case "stationupdatesurface":
                return DrawingKind.Station;
            case "flowdata": case "netmearge": case "pipeplan": return DrawingKind.Pipe;
            case "multiprofile": case "profilelength": case "profilelevel": case "quickprofile": return DrawingKind.Profile;
            case "singleprofile": case "tempworkdev": case "walldev": return DrawingKind.Profile;
            case "crosssectionfile": case "pipecrosssection": case "pipesection": case "singlecross": return DrawingKind.Section;
            case "surfaceelev": return DrawingKind.Surface;
            case "arctoline": case "areasum": case "attribute2text": case "atttextoutput": return DrawingKind.Symbol;
            case "blockdedup": case "blocklayermerge": case "blockleader": case "blocknestededit": return DrawingKind.Symbol;
            case "blockredefine": case "blockrename": case "borderinsert": case "bordernumber": return DrawingKind.Symbol;
            case "breakpoint": case "calculator": case "centermark": case "circlediv": return DrawingKind.Symbol;
            case "copypaste": case "curvereverse": case "diminput": case "earthworkconfig": return DrawingKind.Symbol;
            case "entity2block": case "keymaplayout": case "layercmd": case "leader": return DrawingKind.Symbol;
            case "leaderselect": case "leadervertex": case "maplayers": case "multijoin": return DrawingKind.Symbol;
            case "odlayer": case "outline": case "polybuffer": case "polycross": return DrawingKind.Symbol;
            case "polyoutline": case "quicktext": case "rotateobj": case "selectdim": return DrawingKind.Symbol;
            case "text2attribute": case "textcopy": case "textfinder": case "textframe": return DrawingKind.Symbol;
            case "textnumbering": case "textoffset": case "textstylereplace": case "tracepoly": return DrawingKind.Symbol;
            case "txtnumvariation": case "vportcoord": case "xdata2layer": return DrawingKind.Symbol;
            default:
                return DrawingKind.Generic;
        }
    }

        public static string Draw(string featureKey, string command, string title,
        IReadOnlyDictionary<string, double> numbers, IReadOnlyDictionary<string, string> texts,
        ZwGeo.Point3d anchor, double scale = 1.0)
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return ApplyReceipt.Refused(featureKey, command, "NO_DOCUMENT");

        var kind = KindOf(featureKey);
        string layer = LayerFor(kind);
        var created = new List<ZwDb.ObjectId>();

        try
        {
            using (doc.LockDocument())
            {
                int before = CountEntities(doc);

                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    EnsureLayer(tr, doc.Database, layer);
                    EnsureLayer(tr, doc.Database, MetaLayer);
                    var ms = ModelSpace(tr, doc, forWrite: true);

                    switch (kind)
                    {
                        case DrawingKind.Pipe:
                            DrawPipe(tr, ms, layer, numbers, anchor, scale, created);
                            break;
                        case DrawingKind.Tank:
                            DrawTank(tr, ms, layer, numbers, anchor, scale, created);
                            break;
                        case DrawingKind.Symbol:
                            DrawSymbol(tr, ms, layer, numbers, anchor, scale, created);
                            break;
                        case DrawingKind.Topology:
                            DrawTopology(tr, ms, layer, numbers, anchor, scale, created);
                            break;
                        case DrawingKind.Section:
                            DrawSection(tr, ms, layer, numbers, anchor, scale, created);
                            break;
                        case DrawingKind.Profile:
                            DrawProfile(tr, ms, layer, numbers, anchor, scale, created);
                            break;
                        case DrawingKind.Volume:
                            DrawVolume(tr, ms, layer, numbers, anchor, scale, created);
                            break;
                        case DrawingKind.Surface:
                            DrawSurface(tr, ms, layer, numbers, anchor, scale, created);
                            break;
                        case DrawingKind.Station:
                            DrawStation(tr, ms, layer, numbers, anchor, scale, created);
                            break;
                        default:
                            DrawGeneric(tr, ms, layer, numbers, texts, title, anchor, scale, created);
                            break;
                    }

                    AddCaption(tr, ms, layer, title, numbers, anchor, scale, created);
                    tr.Commit();
                }

                try { doc.SendStringToExecute("_.ZOOM\n_E\n", true, false, false); } catch { }

                int after = CountEntities(doc);
                var (ok, detail) = Readback(doc, layer, created, kind, numbers, scale);
                int added = after - before;
                if (added < 0) added = created.Count;

                if (!ok)
                {
                    foreach (var id in created) Erase(doc, id);
                    return ApplyReceipt.Rollback(featureKey, command, created.Count);
                }

                string rb = "kind=" + kind + " added=" + added.ToString(CultureInfo.InvariantCulture) +
                            " " + detail + " scale=" + scale.ToString("0.###", CultureInfo.InvariantCulture) +
                            " @(" + anchor.X.ToString("0.###", CultureInfo.InvariantCulture) + "," +
                            anchor.Y.ToString("0.###", CultureInfo.InvariantCulture) + ")";
                return ApplyReceipt.Format(featureKey, command, layer, added, 0, rb, true);
            }
        }
        catch (Exception ex)
        {
            try { foreach (var id in created) Erase(doc, id); } catch { }
            return ApplyReceipt.Refused(featureKey, command, ex.GetType().Name + ":" + ex.Message);
        }
    }


    private static void DrawPipe(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        double length = Num(n, "hydraulic_length", Num(n, "length", 120.5)) * s;
        double dMm = Num(n, "diameter", 300);
        double d = Math.Max(dMm / 1000.0, 0.05) * s;

        AddLine(tr, ms, layer, a, new ZwGeo.Point3d(a.X + length, a.Y, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X, a.Y - d / 2, a.Z),
            new ZwGeo.Point3d(a.X + length, a.Y - d / 2, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X, a.Y + d / 2, a.Z),
            new ZwGeo.Point3d(a.X + length, a.Y + d / 2, a.Z), created);
        for (double x = 0; x <= length + 1e-9; x += Math.Max(length / 6.0, 0.001))
            AddCircle(tr, ms, layer, new ZwGeo.Point3d(a.X + x, a.Y, a.Z), Math.Max(d * 0.35, 0.05), created);
    }

    private static void DrawTank(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        double dia = Math.Max(Num(n, "diameter", 2.0), 0.1) * s;
        double r = dia / 2.0;
        double init = Num(n, "level_init", 2.5) * s;
        AddCircle(tr, ms, layer, a, r, created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X - r, a.Y + init, a.Z),
            new ZwGeo.Point3d(a.X + r, a.Y + init, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X - r, a.Y, a.Z),
            new ZwGeo.Point3d(a.X + r, a.Y, a.Z), created);
    }

    private static void DrawSymbol(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        double h = Math.Max(Num(n, "size", 1.0), 0.2) * s;
        var p1 = new ZwGeo.Point3d(a.X, a.Y, a.Z);
        var p2 = new ZwGeo.Point3d(a.X + h, a.Y, a.Z);
        var p3 = new ZwGeo.Point3d(a.X + h, a.Y + h * 0.8, a.Z);
        var p4 = new ZwGeo.Point3d(a.X, a.Y + h * 0.8, a.Z);
        AddLine(tr, ms, layer, p1, p2, created);
        AddLine(tr, ms, layer, p2, p3, created);
        AddLine(tr, ms, layer, p3, p4, created);
        AddLine(tr, ms, layer, p4, p1, created);
        AddLine(tr, ms, layer, p1, p3, created);
        AddLine(tr, ms, layer, p2, p4, created);
    }

    private static void DrawTopology(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        int nodes = (int)Math.Min(Math.Max(Num(n, "nodes", 4), 2), 12);
        double span = Math.Max(Num(n, "length", 20.0), 5.0) * s;
        var pts = new List<ZwGeo.Point3d>();
        for (int i = 0; i < nodes; i++)
            pts.Add(new ZwGeo.Point3d(a.X + span * i / Math.Max(nodes - 1, 1),
                a.Y + (i % 2 == 0 ? 0 : span * 0.15), a.Z));
        for (int i = 0; i + 1 < pts.Count; i++) AddLine(tr, ms, layer, pts[i], pts[i + 1], created);
        foreach (var p in pts) AddCircle(tr, ms, layer, p, Math.Max(span * 0.02, 0.05), created);
    }

    private static void DrawSection(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        double width = Math.Max(Num(n, "width", 1.3), 0.5) * s;
        double depth = Math.Max(Num(n, "depth", 2.2), 0.5) * s;
        double pave = Math.Max(Num(n, "pavement", 0.2), 0.0) * s;
        double od = Math.Max(Num(n, "diameter", 0.5), 0.1) * s;
        double sideSlope = Math.Max(Num(n, "slope", 0.3), 0.0) * depth;
        var topL = new ZwGeo.Point3d(a.X - sideSlope, a.Y, a.Z);
        var topR = new ZwGeo.Point3d(a.X + width + sideSlope, a.Y, a.Z);
        var botL = new ZwGeo.Point3d(a.X, a.Y - depth, a.Z);
        var botR = new ZwGeo.Point3d(a.X + width, a.Y - depth, a.Z);
        AddLine(tr, ms, layer, topL, topR, created);
        if (pave > 0 && pave < depth)
            AddLine(tr, ms, layer, new ZwGeo.Point3d(topL.X, a.Y - pave, a.Z), new ZwGeo.Point3d(topR.X, a.Y - pave, a.Z), created);
        AddLine(tr, ms, layer, topL, botL, created);
        AddLine(tr, ms, layer, botL, botR, created);
        AddLine(tr, ms, layer, botR, topR, created);
        AddCircle(tr, ms, layer, new ZwGeo.Point3d(a.X + width / 2.0, a.Y - depth + od / 2.0, a.Z), od / 2.0, created);
    }

    private static void DrawProfile(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        double length = Math.Max(Num(n, "length", 100.0), 5.0) * s;
        double startEl = Num(n, "start_el", 97.60);
        double drop = Math.Max(Num(n, "drop", 0.50), 0.05);
        double cover = Math.Max(Num(n, "cover", 1.80), 0.50);
        double od = Math.Max(Num(n, "diameter", 0.50), 0.15);
        double vex = Math.Max(Num(n, "vex", 10.0), 1.0);
        double baseEl = startEl - drop - 1.0;

        double MapY(double el) => a.Y + (el - baseEl) * vex * s;
        double g0 = MapY(startEl + od + cover);
        double g1 = MapY(startEl + od + cover + 0.25);
        double i0 = MapY(startEl);
        double i1 = MapY(startEl - drop);
        double c0 = MapY(startEl + od);
        double c1 = MapY(startEl - drop + od);

        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X, g0, a.Z), new ZwGeo.Point3d(a.X + length, g1, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X, i0, a.Z), new ZwGeo.Point3d(a.X + length, i1, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X, c0, a.Z), new ZwGeo.Point3d(a.X + length, c1, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X, g0, a.Z), new ZwGeo.Point3d(a.X, i0, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X + length, g1, a.Z), new ZwGeo.Point3d(a.X + length, i1, a.Z), created);
    }

    private static void DrawVolume(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        double width = Math.Max(Num(n, "width", 10.0), 1.0) * s;
        double hCut = Math.Max(Num(n, "cut", 1.5), 0.0) * s;
        double hFill = Math.Max(Num(n, "fill", 1.0), 0.0) * s;
        var egL = new ZwGeo.Point3d(a.X, a.Y, a.Z);
        var egR = new ZwGeo.Point3d(a.X + width, a.Y, a.Z);
        var fgL = new ZwGeo.Point3d(a.X, a.Y - hCut, a.Z);
        var fgR = new ZwGeo.Point3d(a.X + width, a.Y + hFill, a.Z);
        AddLine(tr, ms, layer, egL, egR, created);
        AddLine(tr, ms, layer, fgL, fgR, created);
        AddLine(tr, ms, layer, egL, fgL, created);
        AddLine(tr, ms, layer, egR, fgR, created);
    }

    private static void DrawSurface(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        int gx = 6, gy = 5;
        double cell = Math.Max(Num(n, "cell", 2.0), 0.5) * s;
        var grid = new ZwGeo.Point3d[gx, gy];
        for (int i = 0; i < gx; i++)
            for (int j = 0; j < gy; j++)
                grid[i, j] = new ZwGeo.Point3d(a.X + i * cell, a.Y + j * cell,
                    a.Z + Math.Sin(i * 0.8) * Math.Cos(j * 0.8) * cell * 0.3);
        for (int i = 0; i < gx; i++)
            for (int j = 0; j < gy - 1; j++) AddLine(tr, ms, layer, grid[i, j], grid[i, j + 1], created);
        for (int j = 0; j < gy; j++)
            for (int i = 0; i < gx - 1; i++) AddLine(tr, ms, layer, grid[i, j], grid[i + 1, j], created);
    }

    private static void DrawStation(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        double step = Math.Max(Num(n, "interval", 20.0), 0.5) * s;
        int cnt = (int)Math.Min(Math.Max(Num(n, "count", 6), 2), 20);
        double radius = Math.Max(step * 0.06, 0.05);
        for (int i = 0; i < cnt; i++)
        {
            var p = new ZwGeo.Point3d(a.X + i * step, a.Y, a.Z);
            AddCircle(tr, ms, layer, p, radius, created);
            AddLine(tr, ms, layer, p, new ZwGeo.Point3d(p.X, p.Y + step * 0.35, p.Z), created);
            AddText(tr, ms, layer, "No." + (i + 1).ToString(CultureInfo.InvariantCulture),
                new ZwGeo.Point3d(p.X, p.Y + step * 0.4, p.Z), Math.Max(step * 0.12, 0.08), created);
        }
    }

    private static void DrawGeneric(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        IReadOnlyDictionary<string, double> n, IReadOnlyDictionary<string, string> t, string title,
        ZwGeo.Point3d a, double s, List<ZwDb.ObjectId> created)
    {
        double w = 12 * s, h = 6 * s;
        AddRect(tr, ms, layer, a, w, h, created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X, a.Y + h * 0.72, a.Z),
            new ZwGeo.Point3d(a.X + w, a.Y + h * 0.72, a.Z), created);
        AddText(tr, ms, layer, title, new ZwGeo.Point3d(a.X + w * 0.05, a.Y + h * 0.78, a.Z), h * 0.14, created);
        int row = 0;
        foreach (var kv in n)
        {
            if (row >= 4) break;
            AddText(tr, ms, layer,
                kv.Key + " = " + kv.Value.ToString("0.###", CultureInfo.InvariantCulture),
                new ZwGeo.Point3d(a.X + w * 0.05, a.Y + h * (0.58 - row * 0.13), a.Z), h * 0.10, created);
            row++;
        }
    }


    private static string LayerFor(DrawingKind k)
    {
        switch (k)
        {
            case DrawingKind.Pipe: return "PPIEP_HYD_PIPE";
            case DrawingKind.Tank: return "PPIEP_HYD_TANK";
            case DrawingKind.Symbol: return "PPIEP_HYD_SYMBOL";
            case DrawingKind.Topology: return "PPIEP_HYD_TOPOLOGY";
            case DrawingKind.Section: return "PPIEP_PROFILE_SECTION";
            case DrawingKind.Profile: return "PPIEP_PROFILE_LINE";
            case DrawingKind.Volume: return "PPIEP_EARTHWORK";
            case DrawingKind.Surface: return "PPIEP_TERRAIN_SURFACE";
            case DrawingKind.Station: return "PPIEP_STATION";
            default: return "PPIEP_RESULT";
        }
    }

        private static void AddCaption(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        string title, IReadOnlyDictionary<string, double> n, ZwGeo.Point3d a, double s,
        List<ZwDb.ObjectId> created)
    {
        string head = string.IsNullOrWhiteSpace(title) ? "ppiep 결과" : title;
        AddText(tr, ms, MetaLayer, head, new ZwGeo.Point3d(a.X, a.Y - 4.0 * s, a.Z), 0.9 * s, created);
        int i = 0;
        foreach (var kv in n)
        {
            if (i >= 3) break;
            string line = kv.Key + "=" + kv.Value.ToString("0.###", CultureInfo.InvariantCulture);
            AddText(tr, ms, MetaLayer, line, new ZwGeo.Point3d(a.X, a.Y - (5.2 + i * 0.9) * s, a.Z), 0.6 * s, created);
            i++;
        }
    }

    private static void AddLine(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        ZwGeo.Point3d p1, ZwGeo.Point3d p2, List<ZwDb.ObjectId> created)
    {
        var e = new ZwDb.Line(p1, p2) { Layer = layer };
        created.Add(ms.AppendEntity(e));
        tr.AddNewlyCreatedDBObject(e, true);
    }

    private static void AddCircle(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        ZwGeo.Point3d c, double r, List<ZwDb.ObjectId> created)
    {
        var e = new ZwDb.Circle(c, ZwGeo.Vector3d.ZAxis, Math.Max(r, 0.01)) { Layer = layer };
        created.Add(ms.AppendEntity(e));
        tr.AddNewlyCreatedDBObject(e, true);
    }

    private static void AddRect(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        ZwGeo.Point3d a, double w, double h, List<ZwDb.ObjectId> created)
    {
        AddLine(tr, ms, layer, a, new ZwGeo.Point3d(a.X + w, a.Y, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X + w, a.Y, a.Z), new ZwGeo.Point3d(a.X + w, a.Y + h, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X + w, a.Y + h, a.Z), new ZwGeo.Point3d(a.X, a.Y + h, a.Z), created);
        AddLine(tr, ms, layer, new ZwGeo.Point3d(a.X, a.Y + h, a.Z), a, created);
    }

    private static void AddText(ZwDb.Transaction tr, ZwDb.BlockTableRecord ms, string layer,
        string s, ZwGeo.Point3d p, double height, List<ZwDb.ObjectId> created)
    {
        var e = new ZwDb.DBText
        {
            Position = p,
            TextString = s ?? string.Empty,
            Height = Math.Max(height, 0.05),
            Layer = layer,
        };
        var styleId = CadTextStyle.Resolve(tr, ms.Database, ensureKoreanFallback: true);
        if (styleId.HasValue) e.TextStyleId = styleId.Value;
        created.Add(ms.AppendEntity(e));
        tr.AddNewlyCreatedDBObject(e, true);
    }

    private static double Num(IReadOnlyDictionary<string, double> n, string key, double fallback)
        => n != null && n.TryGetValue(key, out var v) && !double.IsNaN(v) ? v : fallback;

    private static ZwDb.BlockTableRecord ModelSpace(ZwDb.Transaction tr, ZwDoc doc, bool forWrite)
    {
        var bt = (ZwDb.BlockTable)tr.GetObject(doc.Database.BlockTableId, ZwDb.OpenMode.ForRead);
        return (ZwDb.BlockTableRecord)tr.GetObject(bt[ZwDb.BlockTableRecord.ModelSpace],
            forWrite ? ZwDb.OpenMode.ForWrite : ZwDb.OpenMode.ForRead);
    }

    private static void EnsureLayer(ZwDb.Transaction tr, ZwDb.Database db, string name)
    {
        var lt = (ZwDb.LayerTable)tr.GetObject(db.LayerTableId, ZwDb.OpenMode.ForRead);
        if (lt.Has(name)) return;
        lt.UpgradeOpen();
        var ltr = new ZwDb.LayerTableRecord { Name = name };
        lt.Add(ltr);
        tr.AddNewlyCreatedDBObject(ltr, true);
    }

    private static void Erase(ZwDoc doc, ZwDb.ObjectId id)
    {
        try
        {
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var obj = tr.GetObject(id, ZwDb.OpenMode.ForWrite);
                obj?.Erase();
                tr.Commit();
            }
        }
        catch {  }
    }

    private static int CountEntities(ZwDoc doc)
    {
        int n = 0;
        using (var tr = doc.Database.TransactionManager.StartTransaction())
        {
            var ms = ModelSpace(tr, doc, forWrite: false);
            foreach (var id in ms) { _ = id; n++; }
        }
        return n;
    }

        private static (bool ok, string detail) Readback(ZwDoc doc, string layer,
        List<ZwDb.ObjectId> created, DrawingKind kind, IReadOnlyDictionary<string, double> n, double s)
    {
        if (created.Count == 0) return (false, "entities=0");

        int onLayer = 0;
        double extent = 0;
        using (var tr = doc.Database.TransactionManager.StartTransaction())
        {
            foreach (var id in created)
            {
                var obj = tr.GetObject(id, ZwDb.OpenMode.ForRead) as ZwDb.Entity;
                if (obj == null) continue;
                if (obj.Layer == layer || obj.Layer == MetaLayer) onLayer++;
                if (obj is ZwDb.Line ln) extent += ln.Length;
                else if (obj is ZwDb.Circle c) extent += c.Radius * 2;
            }
        }
        bool ok = onLayer == created.Count && extent > 0;
        return (ok, "entities=" + created.Count.ToString(CultureInfo.InvariantCulture) +
                    " on_layer=" + onLayer.ToString(CultureInfo.InvariantCulture) +
                    " extent=" + extent.ToString("0.###", CultureInfo.InvariantCulture));
    }
}