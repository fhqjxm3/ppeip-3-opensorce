using System;
using System.Globalization;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwDoc = ZwSoft.ZwCAD.ApplicationServices.Document;
using ZwDb = ZwSoft.ZwCAD.DatabaseServices;
using ZwGeo = ZwSoft.ZwCAD.Geometry;

namespace ppiep.Cad.ZWCAD;

public sealed class CadApplyHost : IPageApplyHost
{
    private const string PipeLayer = "PPIEP_HYD_PIPE";
    private const string TankLayer = "PPIEP_HYD_TANK";
    private const string PumpLayer = "PPIEP_HYD_PUMP";
    private const string ValveLayer = "PPIEP_HYD_VALVE";
    private const string TopoLayer = "PPIEP_HYD_TOPOLOGY";

    public string Apply(PageDefinition page, string mode)
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return ApplyReceipt.Refused(page.FeatureKey, page.Command, "NO_DOCUMENT");

        try
        {
            using (doc.LockDocument())
            {
                switch (page.FeatureKey)
                {
                    case "netpipe": return ApplyPipe(doc, page, mode);
                    case "nettank": return ApplyTank(doc, page, mode);
                    case "netpump": return ApplySymbol(doc, page, mode, "PPIEP_PUMP", PumpLayer, 3);
                    case "netvalve": return ApplySymbol(doc, page, mode, "PPIEP_VALVE", ValveLayer, 4);
                    case "netmodelbuilder": return ApplyTopology(doc, page, mode);
                    case "conduitedit":
                        return ApplyReceipt.Refused(page.FeatureKey, page.Command, "NO_TARGET_ENTITY");
                    default:
                        return ApplyReceipt.Refused(page.FeatureKey, page.Command, "HOST_WRITE_NOT_IMPLEMENTED");
                }
            }
        }
        catch (System.Exception ex)
        {
            return ApplyReceipt.Refused(page.FeatureKey, page.Command, ex.GetType().Name);
        }
    }

    private static string ApplyPipe(ZwDoc doc, PageDefinition page, string mode)
    {
        double length = ParamValue(page, "hydraulic_length", 120.5);
        double diameterMm = ParamValue(page, "diameter", 300);

        ZwDb.ObjectId lineId;
        using (var tr = doc.Database.TransactionManager.StartTransaction())
        {
            EnsureLayer(tr, doc.Database, PipeLayer);
            var ms = ModelSpace(tr, doc, forWrite: true);
            var line = new ZwDb.Line(new ZwGeo.Point3d(0, 0, 0), new ZwGeo.Point3d(length, 0, 0)) { Layer = PipeLayer };
            lineId = ms.AppendEntity(line);
            tr.AddNewlyCreatedDBObject(line, true);
            tr.Commit();
        }

        int count = 0;
        double total = 0;
        using (var tr2 = doc.Database.TransactionManager.StartTransaction())
        {
            var created = (ZwDb.Line)tr2.GetObject(lineId, ZwDb.OpenMode.ForRead);
            if (created.Layer == PipeLayer) { count = 1; total = created.Length; }
        }

        if (count != 1 || Math.Abs(total - length) > 1e-6)
        {
            Erase(doc, lineId);
            return ApplyReceipt.Rollback(page.FeatureKey, page.Command, 1);
        }

        string rb = "lines=" + count.ToString(CultureInfo.InvariantCulture) +
                    " length=" + total.ToString("0.###", CultureInfo.InvariantCulture) +
                    " d=" + diameterMm.ToString("0.###", CultureInfo.InvariantCulture) + "mm mode=" + mode;
        return ApplyReceipt.Format(page.FeatureKey, page.Command, PipeLayer, 1, 0, rb, true);
    }

    private static string ApplyTank(ZwDoc doc, PageDefinition page, string mode)
    {
        double diameter = ParamValue(page, "diameter", 2.0);
        double bottomZ = ParamValue(page, "bottom_z", 50);
        double initLevel = ParamValue(page, "level_init", 2.5);
        double r = Math.Max(diameter, 0.001) / 2.0;

        ZwDb.ObjectId refId;
        using (var tr = doc.Database.TransactionManager.StartTransaction())
        {
            EnsureLayer(tr, doc.Database, TankLayer);
            var blockId = EnsureBlockDef(tr, doc.Database, "PPIEP_TANK", (btr, t) =>
            {
                var circle = new ZwDb.Circle(ZwGeo.Point3d.Origin, ZwGeo.Vector3d.ZAxis, r) { Layer = TankLayer };
                btr.AppendEntity(circle); t.AddNewlyCreatedDBObject(circle, true);
                var level = new ZwDb.Line(new ZwGeo.Point3d(-r, 0, 0), new ZwGeo.Point3d(r, 0, 0)) { Layer = TankLayer };
                btr.AppendEntity(level); t.AddNewlyCreatedDBObject(level, true);
            });
            var ms = ModelSpace(tr, doc, forWrite: true);
            var br = new ZwDb.BlockReference(new ZwGeo.Point3d(0, 0, 0), blockId) { Layer = TankLayer };
            refId = ms.AppendEntity(br);
            tr.AddNewlyCreatedDBObject(br, true);
            tr.Commit();
        }

        string name = "";
        double x = 0, y = 0;
        using (var tr2 = doc.Database.TransactionManager.StartTransaction())
        {
            var br = (ZwDb.BlockReference)tr2.GetObject(refId, ZwDb.OpenMode.ForRead);
            name = br.Name;
            x = br.Position.X;
            y = br.Position.Y;
        }

        if (name != "PPIEP_TANK")
        {
            Erase(doc, refId);
            return ApplyReceipt.Rollback(page.FeatureKey, page.Command, 1);
        }

        string rb = "block=" + name + " r=" + r.ToString("0.###", CultureInfo.InvariantCulture) +
                    " bottom=" + bottomZ.ToString("0.###", CultureInfo.InvariantCulture) +
                    " surface=" + (bottomZ + initLevel).ToString("0.###", CultureInfo.InvariantCulture) +
                    " @" + x.ToString("0.###", CultureInfo.InvariantCulture) + "," + y.ToString("0.###", CultureInfo.InvariantCulture);
        return ApplyReceipt.Format(page.FeatureKey, page.Command, TankLayer, 1, 0, rb, true);
    }

    private static string ApplySymbol(ZwDoc doc, PageDefinition page, string mode,
        string blockName, string layer, int lineCount)
    {
        ZwDb.ObjectId refId;
        using (var tr = doc.Database.TransactionManager.StartTransaction())
        {
            EnsureLayer(tr, doc.Database, layer);
            var blockId = EnsureBlockDef(tr, doc.Database, blockName, (btr, t) =>
            {
                for (int i = 0; i < lineCount; i++)
                {
                    var (a, b) = SymbolSegment(blockName, i);
                    var ln = new ZwDb.Line(a, b) { Layer = layer };
                    btr.AppendEntity(ln);
                    t.AddNewlyCreatedDBObject(ln, true);
                }
            });
            var ms = ModelSpace(tr, doc, forWrite: true);
            var br = new ZwDb.BlockReference(new ZwGeo.Point3d(10, 0, 0), blockId) { Layer = layer };
            refId = ms.AppendEntity(br);
            tr.AddNewlyCreatedDBObject(br, true);
            tr.Commit();
        }

        string name = "";
        using (var tr2 = doc.Database.TransactionManager.StartTransaction())
        {
            var br = (ZwDb.BlockReference)tr2.GetObject(refId, ZwDb.OpenMode.ForRead);
            name = br.Name;
        }

        if (name != blockName)
        {
            Erase(doc, refId);
            return ApplyReceipt.Rollback(page.FeatureKey, page.Command, 1);
        }

        string rb = "block=" + name + " segments=" + lineCount.ToString(CultureInfo.InvariantCulture) + " mode=" + mode;
        return ApplyReceipt.Format(page.FeatureKey, page.Command, layer, 1, 0, rb, true);
    }

    private static (ZwGeo.Point3d, ZwGeo.Point3d) SymbolSegment(string blockName, int i)
    {
        if (blockName == "PPIEP_PUMP")
        {
            switch (i)
            {
                case 0: return (new ZwGeo.Point3d(0, 0, 0), new ZwGeo.Point3d(1, 0, 0));
                case 1: return (new ZwGeo.Point3d(1, 0, 0), new ZwGeo.Point3d(0.5, 0.8, 0));
                default: return (new ZwGeo.Point3d(0.5, 0.8, 0), new ZwGeo.Point3d(0, 0, 0));
            }
        }
        switch (i)
        {
            case 0: return (new ZwGeo.Point3d(0, 0.6, 0), new ZwGeo.Point3d(1, -0.6, 0));
            case 1: return (new ZwGeo.Point3d(0, -0.6, 0), new ZwGeo.Point3d(1, 0.6, 0));
            case 2: return (new ZwGeo.Point3d(0, -0.6, 0), new ZwGeo.Point3d(0, 0.6, 0));
            default: return (new ZwGeo.Point3d(1, -0.6, 0), new ZwGeo.Point3d(1, 0.6, 0));
        }
    }

    private static string ApplyTopology(ZwDoc doc, PageDefinition page, string mode)
    {
        var ids = new System.Collections.Generic.List<ZwDb.ObjectId>();
        using (var tr = doc.Database.TransactionManager.StartTransaction())
        {
            EnsureLayer(tr, doc.Database, TopoLayer);
            var ms = ModelSpace(tr, doc, forWrite: true);
            var a = new ZwDb.Line(new ZwGeo.Point3d(0, 0, 0), new ZwGeo.Point3d(10, 0, 0)) { Layer = TopoLayer };
            var b = new ZwDb.Line(new ZwGeo.Point3d(10, 0, 0), new ZwGeo.Point3d(20, 0, 0)) { Layer = TopoLayer };
            ids.Add(ms.AppendEntity(a)); tr.AddNewlyCreatedDBObject(a, true);
            ids.Add(ms.AppendEntity(b)); tr.AddNewlyCreatedDBObject(b, true);
            tr.Commit();
        }

        int count = 0;
        double total = 0;
        using (var tr2 = doc.Database.TransactionManager.StartTransaction())
        {
            foreach (var id in ids)
            {
                var ln = (ZwDb.Line)tr2.GetObject(id, ZwDb.OpenMode.ForRead);
                if (ln.Layer != TopoLayer) continue;
                count++;
                total += ln.Length;
            }
        }

        if (count != 2 || Math.Abs(total - 20.0) > 1e-6)
        {
            foreach (var id in ids) Erase(doc, id);
            return ApplyReceipt.Rollback(page.FeatureKey, page.Command, ids.Count);
        }

        string rb = "lines=" + count.ToString(CultureInfo.InvariantCulture) +
                    " total=" + total.ToString("0.###", CultureInfo.InvariantCulture) + " mode=" + mode;
        return ApplyReceipt.Format(page.FeatureKey, page.Command, TopoLayer, count, 0, rb, true);
    }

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

    private static ZwDb.ObjectId EnsureBlockDef(ZwDb.Transaction tr, ZwDb.Database db, string name,
        Action<ZwDb.BlockTableRecord, ZwDb.Transaction> build)
    {
        var bt = (ZwDb.BlockTable)tr.GetObject(db.BlockTableId, ZwDb.OpenMode.ForRead);
        if (bt.Has(name)) return bt[name];
        bt.UpgradeOpen();
        var btr = new ZwDb.BlockTableRecord { Name = name };
        var id = bt.Add(btr);
        tr.AddNewlyCreatedDBObject(btr, true);
        build(btr, tr);
        return id;
    }

    private static void Erase(ZwDoc doc, ZwDb.ObjectId id)
    {
        using (var tr = doc.Database.TransactionManager.StartTransaction())
        {
            var obj = (ZwDb.Entity)tr.GetObject(id, ZwDb.OpenMode.ForWrite);
            obj.Erase();
            tr.Commit();
        }
    }

    private static double ParamValue(PageDefinition page, string key, double fallback)
    {
        foreach (var p in page.Params)
        {
            if (p.Key != key) continue;
            if (double.TryParse(p.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return v;
        }
        return fallback;
    }
}