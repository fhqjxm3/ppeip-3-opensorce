using System;
using System.Collections.Generic;
using System.Linq;
using ppiep.Core;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;

namespace ppiep.Cad.ZWCAD;

internal static class EngineeringProfileDrawer
{
    public static (int Segments, int Circles, int Labels) Draw(Document doc, ShowcaseDrawingPlan plan)
    {
        if (doc == null) throw new ArgumentNullException(nameof(doc));
        if (plan == null) throw new ArgumentNullException(nameof(plan));

        var guarded = CadDrawingResourceGuard.ClampDrawingPlan(plan);
        plan = guarded.Plan;
        if (guarded.Truncated)
        {
            doc.Editor.WriteMessage(
                $"\n[PPiep 리소스 보호] 대용량·비정상 좌표를 정리해 선 {plan.Segments.Count}개·원 {plan.Circles.Count}개·문자 {plan.Labels.Count}개만 도면에 안전 반영합니다.\n");
        }

        var created = new List<ObjectId>(plan.Segments.Count + plan.Circles.Count + plan.Labels.Count);
        using (doc.LockDocument())
        {
            Database db = doc.Database;
            db.TileMode = true;

            using (var tr = db.TransactionManager.StartTransaction())
            {
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                var layerIds = new Dictionary<string, ObjectId>(StringComparer.Ordinal);
                ObjectId EnsureLayer(string layerName)
                {
                    if (layerIds.TryGetValue(layerName, out ObjectId cached)) return cached;
                    if (lt.Has(layerName))
                    {
                        ObjectId existing = lt[layerName];
                        layerIds[layerName] = existing;
                        return existing;
                    }

                    if (!lt.IsWriteEnabled) lt.UpgradeOpen();
                    var rec = new LayerTableRecord { Name = layerName, IsPlottable = true };
                    ObjectId createdId = lt.Add(rec);
                    tr.AddNewlyCreatedDBObject(rec, true);
                    layerIds[layerName] = createdId;
                    return createdId;
                }

                var ms = (BlockTableRecord)tr.GetObject(
                    SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                ObjectId? styleId = CadTextStyle.Resolve(tr, db, ensureKoreanFallback: true);

                foreach (ShowcaseSegment2D s in plan.Segments)
                {
                    ObjectId layerId = EnsureLayer(s.Layer);
                    var ent = new Line(new Point3d(s.X1, s.Y1, 0), new Point3d(s.X2, s.Y2, 0));
                    ent.SetDatabaseDefaults(db);
                    ent.LayerId = layerId;
                    ent.ColorIndex = s.ColorIndex;
                    created.Add(ms.AppendEntity(ent));
                    tr.AddNewlyCreatedDBObject(ent, true);
                }

                foreach (ShowcaseCircle2D c in plan.Circles)
                {
                    ObjectId layerId = EnsureLayer(c.Layer);
                    var ent = new Circle(new Point3d(c.Cx, c.Cy, 0), Vector3d.ZAxis, Math.Max(c.Radius, 0.05));
                    ent.SetDatabaseDefaults(db);
                    ent.LayerId = layerId;
                    ent.ColorIndex = c.ColorIndex;
                    created.Add(ms.AppendEntity(ent));
                    tr.AddNewlyCreatedDBObject(ent, true);
                }

                foreach (ShowcaseLabel2D lb in plan.Labels)
                {
                    ObjectId layerId = EnsureLayer(lb.Layer);
                    var pt = new Point3d(lb.X, lb.Y, 0);
                    var ent = new DBText();
                    ent.SetDatabaseDefaults(db);
                    ent.LayerId = layerId;
                    ent.ColorIndex = lb.ColorIndex;
                    ent.Position = pt;
                    ent.TextString = lb.Text ?? string.Empty;
                    ent.Height = Math.Max(lb.Height, 0.2);
                    if (lb.Centered)
                    {
                        ent.HorizontalMode = TextHorizontalMode.TextCenter;
                        ent.VerticalMode = TextVerticalMode.TextVerticalMid;
                        ent.AlignmentPoint = pt;
                    }

                    if (styleId.HasValue)
                    {
                        ent.TextStyleId = styleId.Value;
                    }

                    created.Add(ms.AppendEntity(ent));
                    tr.AddNewlyCreatedDBObject(ent, true);
                }

                tr.Commit();
            }

            using (var readTr = db.TransactionManager.StartTransaction())
            {
                foreach (ObjectId id in created)
                {
                    if (readTr.GetObject(id, OpenMode.ForRead) is not Entity ent || ent.IsErased)
                    {
                        throw new InvalidOperationException("종단 엔티티 커밋 후 다시 읽기 검증 실패");
                    }
                }

                readTr.Commit();
            }

            double[] xs = plan.Segments.SelectMany(s => new[] { s.X1, s.X2 })
                .Concat(plan.Circles.SelectMany(c => new[] { c.Cx - c.Radius, c.Cx + c.Radius }))
                .DefaultIfEmpty(0).ToArray();
            double[] ys = plan.Segments.SelectMany(s => new[] { s.Y1, s.Y2 })
                .Concat(plan.Circles.SelectMany(c => new[] { c.Cy - c.Radius, c.Cy + c.Radius }))
                .Concat(plan.Labels.Select(l => l.Y))
                .DefaultIfEmpty(0).ToArray();
            double x0 = xs.Min(), x1 = xs.Max(), y0 = ys.Min(), y1 = ys.Max();

            using (var view = doc.Editor.GetCurrentView())
            {
                double aspect = view.Width > 0 && view.Height > 0 ? view.Width / view.Height : 2.0;
                view.CenterPoint = new Point2d((x0 + x1) * 0.5, (y0 + y1) * 0.5);
                view.Width = Math.Max(Math.Max(x1 - x0, 10.0), Math.Max(y1 - y0, 10.0) * aspect) * 1.2;
                view.Height = view.Width / aspect;
                doc.Editor.SetCurrentView(view);
                doc.Editor.Regen();
            }
        }

        return (plan.Segments.Count, plan.Circles.Count, plan.Labels.Count);
    }
}
