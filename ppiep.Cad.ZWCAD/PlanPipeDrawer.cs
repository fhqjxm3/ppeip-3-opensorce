using System;
using System.Collections.Generic;
using System.Linq;
using ppiep.Core;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.Colors;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Geometry;

namespace ppiep.Cad.ZWCAD;

internal static class PlanPipeDrawer
{
    public static (int WallPolylines, int CapsAndCenter, int FlowArrows, int Manholes, int Labels, int ReplacedEntities, int UpdatedMainPipes) Draw(
        Document doc,
        PlanPipeDrawResult result,
        bool drawCenterline = true,
        bool replaceExisting = true)
    {
        if (doc == null) throw new ArgumentNullException(nameof(doc));
        if (result == null) throw new ArgumentNullException(nameof(result));

        int wallCount = 0;
        int capCenterCount = 0;
        int flowArrowCount = 0;
        int mhCount = 0;
        int labelCount = 0;
        int replacedCount = 0;
        int updatedMainCount = 0;
        var created = new List<ObjectId>();

        string resolvedMaterial = string.IsNullOrWhiteSpace(result.PipeMaterial)
            ? PlanPipeMetadata.DefaultPipeMaterial
            : result.PipeMaterial.Trim();

        using (doc.LockDocument())
        {
            Database db = doc.Database;
            db.TileMode = true;

            IReadOnlyList<ObjectId> existingXDataIds = (replaceExisting || (result.ExistingMainUpdates != null && result.ExistingMainUpdates.Count > 0))
                ? DrawingDataExtractor.SelectObjectIdsByNativeFilter(
                    doc,
                    new SelectionFilter(new[]
                    {
                        new TypedValue((int)DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName)
                    }))
                : Array.Empty<ObjectId>();

            var targetHandles = new HashSet<string>(
                result.Pipes.Select(p => p.SourceHandle).Where(h => !string.IsNullOrWhiteSpace(h)),
                StringComparer.OrdinalIgnoreCase);
            var erasedIds = new HashSet<ObjectId>();

            using (var tr = db.TransactionManager.StartTransaction())
            {
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                var layerIds = new Dictionary<string, ObjectId>(StringComparer.Ordinal);

                ObjectId EnsureLayer(string layerName, short aciColor)
                {
                    if (layerIds.TryGetValue(layerName, out ObjectId cached)) return cached;
                    if (lt.Has(layerName))
                    {
                        ObjectId existing = lt[layerName];
                        layerIds[layerName] = existing;
                        return existing;
                    }

                    if (!lt.IsWriteEnabled) lt.UpgradeOpen();
                    var rec = new LayerTableRecord
                    {
                        Name = layerName,
                        Color = Color.FromColorIndex(ColorMethod.ByAci, aciColor),
                        IsPlottable = true
                    };
                    ObjectId createdId = lt.Add(rec);
                    tr.AddNewlyCreatedDBObject(rec, true);
                    layerIds[layerName] = createdId;
                    return createdId;
                }

                if (replaceExisting && targetHandles.Count > 0 && existingXDataIds.Count > 0)
                {
                    foreach (ObjectId oldId in existingXDataIds)
                    {
                        if (tr.GetObject(oldId, OpenMode.ForRead) is not Entity oldEnt || oldEnt.IsErased)
                            continue;
                        if (targetHandles.Contains(oldEnt.Handle.ToString()))
                            continue;
                        if (!DrawingDataExtractor.TryReadPlanPipeXData(oldEnt, out PlanPipeXDataMeta? oldMeta, out _)
                            || oldMeta == null
                            || string.IsNullOrWhiteSpace(oldMeta.SourceHandle)
                            || !targetHandles.Contains(oldMeta.SourceHandle))
                            continue;

                        oldEnt.UpgradeOpen();
                        oldEnt.Erase();
                        replacedCount++;
                        erasedIds.Add(oldId);
                    }
                }

                ObjectId pipeLayerId = EnsureLayer(result.Style.LayerName, result.Style.ColorIndex);
                ObjectId centerLayerId = EnsureLayer(PlanPipeDrawEngine.CenterlineLayerName, 8);
                ObjectId labelLayerId = EnsureLayer(PlanPipeDrawEngine.LabelLayerName, 7);
                ObjectId mhLayerId = EnsureLayer(PlanPipeDrawEngine.ManholeLayerName, 3);

                EnsureRegApp(tr, db, PlanPipeMetadata.XDataAppName);

                var ms = (BlockTableRecord)tr.GetObject(
                    SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                ObjectId? styleId = CadTextStyle.Resolve(tr, db, ensureKoreanFallback: true);

                void AttachPipeXData(Entity ent, string payload, string role)
                {
                    using var rb = new ResultBuffer(
                        new TypedValue((int)DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName),
                        new TypedValue((int)DxfCode.ExtendedDataAsciiString, payload),
                        new TypedValue((int)DxfCode.ExtendedDataAsciiString, role));
                    ent.XData = rb;
                }

                void AppendPoly(IReadOnlyList<(double X, double Y)> pts, IReadOnlyList<double>? bulges, bool closed, ObjectId layerId, short aci, string? xdataPayload = null, string? xdataRole = null)
                {
                    if (pts == null || pts.Count < 2) return;
                    var pl = new Polyline(pts.Count);
                    for (int i = 0; i < pts.Count; i++)
                    {
                        double b = (bulges != null && i < bulges.Count) ? bulges[i] : 0.0;
                        pl.AddVertexAt(i, new Point2d(pts[i].X, pts[i].Y), b, 0.0, 0.0);
                    }
                    pl.Closed = closed;
                    pl.SetDatabaseDefaults(db);
                    pl.LayerId = layerId;
                    pl.ColorIndex = aci;
                    created.Add(ms.AppendEntity(pl));
                    tr.AddNewlyCreatedDBObject(pl, true);
                    if (!string.IsNullOrEmpty(xdataPayload) && !string.IsNullOrEmpty(xdataRole))
                        AttachPipeXData(pl, xdataPayload!, xdataRole!);
                }

                void AppendBulgedPoly(IReadOnlyList<PlanPipeWallVertex> verts, bool closed, ObjectId layerId, short aci, string? xdataPayload = null, string? xdataRole = null)
                {
                    if (verts == null || verts.Count < 2) return;
                    var pl = new Polyline(verts.Count);
                    for (int i = 0; i < verts.Count; i++)
                        pl.AddVertexAt(i, new Point2d(verts[i].X, verts[i].Y), verts[i].Bulge, 0.0, 0.0);
                    pl.Closed = closed;
                    pl.SetDatabaseDefaults(db);
                    pl.LayerId = layerId;
                    pl.ColorIndex = aci;
                    created.Add(ms.AppendEntity(pl));
                    tr.AddNewlyCreatedDBObject(pl, true);
                    if (!string.IsNullOrEmpty(xdataPayload) && !string.IsNullOrEmpty(xdataRole))
                        AttachPipeXData(pl, xdataPayload!, xdataRole!);
                }

                foreach (PlanPipeGeometry pipe in result.Pipes)
                {
                    string xPayload = PlanPipeMetadata.FormatPayload(new PlanPipeXDataMeta(
                        result.Style.Service,
                        result.DiameterMm,
                        resolvedMaterial,
                        pipe.TotalLengthM,
                        pipe.Manholes.Count,
                        pipe.SourceHandle));

                    if (pipe.WallPaths != null && pipe.WallPaths.Count > 0)
                    {
                        foreach (PlanPipeWallPath wp in pipe.WallPaths)
                        {
                            if (wp.Vertices == null || wp.Vertices.Count < 2) continue;
                            AppendBulgedPoly(wp.Vertices, wp.IsClosed, pipeLayerId, result.Style.ColorIndex, xPayload, PlanPipeMetadata.RoleWall);
                            wallCount++;
                        }
                    }
                    else
                    {
                        AppendPoly(pipe.LeftWall, null, pipe.IsClosed, pipeLayerId, result.Style.ColorIndex, xPayload, PlanPipeMetadata.RoleWall);
                        wallCount++;
                        AppendPoly(pipe.RightWall, null, pipe.IsClosed, pipeLayerId, result.Style.ColorIndex, xPayload, PlanPipeMetadata.RoleWall);
                        wallCount++;
                    }

                    foreach (var (a, b) in pipe.EndCaps)
                    {
                        var cap = new Line(new Point3d(a.X, a.Y, 0.0), new Point3d(b.X, b.Y, 0.0));
                        cap.SetDatabaseDefaults(db);
                        cap.LayerId = pipeLayerId;
                        cap.ColorIndex = result.Style.ColorIndex;
                        created.Add(ms.AppendEntity(cap));
                        tr.AddNewlyCreatedDBObject(cap, true);
                        AttachPipeXData(cap, xPayload, PlanPipeMetadata.RoleCap);
                        capCenterCount++;
                    }

                    if (drawCenterline && pipe.CenterPoints.Count >= 2)
                    {
                        AppendPoly(pipe.CenterPoints, pipe.CenterBulges, pipe.IsClosed, centerLayerId, 8, xPayload, PlanPipeMetadata.RoleCenter);
                        capCenterCount++;
                    }

                    if (pipe.FlowArrows != null)
                    {
                        foreach (PlanPipeFlowArrow arr in pipe.FlowArrows)
                        {
                            var chevron = new Polyline(3);
                            chevron.AddVertexAt(0, new Point2d(arr.LeftWingX, arr.LeftWingY), 0.0, 0.0, 0.0);
                            chevron.AddVertexAt(1, new Point2d(arr.TipX, arr.TipY), 0.0, 0.0, 0.0);
                            chevron.AddVertexAt(2, new Point2d(arr.RightWingX, arr.RightWingY), 0.0, 0.0, 0.0);
                            chevron.SetDatabaseDefaults(db);
                            chevron.LayerId = pipeLayerId;
                            chevron.ColorIndex = result.Style.ColorIndex;
                            created.Add(ms.AppendEntity(chevron));
                            tr.AddNewlyCreatedDBObject(chevron, true);
                            AttachPipeXData(chevron, xPayload, PlanPipeMetadata.RoleArrow);
                            flowArrowCount++;
                        }
                    }

                    foreach (PlanPipeManhole mh in pipe.Manholes)
                    {
                        double r = Math.Max(mh.Radius, 0.1);
                        var circ = new Circle(new Point3d(mh.Cx, mh.Cy, 0.0), Vector3d.ZAxis, r);
                        circ.SetDatabaseDefaults(db);
                        circ.LayerId = mhLayerId;
                        circ.ColorIndex = 3;
                        created.Add(ms.AppendEntity(circ));
                        tr.AddNewlyCreatedDBObject(circ, true);
                        AttachPipeXData(circ, xPayload, PlanPipeMetadata.RoleManhole);
                        mhCount++;

                        if (mh.CoverRadius > 0.05)
                        {
                            double coverR = Math.Min(r * 0.72, mh.CoverRadius);
                            if (coverR > 0.05)
                            {
                                var cover = new Circle(new Point3d(mh.Cx, mh.Cy, 0.0), Vector3d.ZAxis, coverR);
                                cover.SetDatabaseDefaults(db);
                                cover.LayerId = mhLayerId;
                                cover.ColorIndex = 2;
                                created.Add(ms.AppendEntity(cover));
                                tr.AddNewlyCreatedDBObject(cover, true);
                                AttachPipeXData(cover, xPayload, PlanPipeMetadata.RoleManhole);
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(mh.Label))
                        {
                            var mpt = new Point3d(mh.Cx + r * 1.15, mh.Cy + r * 1.15, 0.0);
                            var mtxt = new DBText();
                            mtxt.SetDatabaseDefaults(db);
                            mtxt.LayerId = labelLayerId;
                            mtxt.ColorIndex = 7;
                            mtxt.Position = mpt;
                            mtxt.TextString = mh.Label;
                            mtxt.Height = Math.Max(r * 0.85, 0.5);
                            mtxt.HorizontalMode = TextHorizontalMode.TextLeft;
                            mtxt.VerticalMode = TextVerticalMode.TextBottom;
                            mtxt.AlignmentPoint = mpt;
                            if (styleId.HasValue)
                                mtxt.TextStyleId = styleId.Value;
                            created.Add(ms.AppendEntity(mtxt));
                            tr.AddNewlyCreatedDBObject(mtxt, true);
                            AttachPipeXData(mtxt, xPayload, PlanPipeMetadata.RoleManhole);
                            labelCount++;
                        }
                    }

                    foreach (PlanPipeLabel lb in pipe.Labels)
                    {
                        var pt = new Point3d(lb.X, lb.Y, 0.0);
                        var txt = new DBText();
                        txt.SetDatabaseDefaults(db);
                        txt.LayerId = labelLayerId;
                        txt.ColorIndex = 7;
                        txt.Position = pt;
                        txt.TextString = lb.Text ?? string.Empty;
                        txt.Height = Math.Max(lb.Height, 0.2);
                        txt.Rotation = lb.RotationRad;
                        txt.HorizontalMode = TextHorizontalMode.TextCenter;
                        txt.VerticalMode = TextVerticalMode.TextVerticalMid;
                        txt.AlignmentPoint = pt;
                        if (styleId.HasValue)
                            txt.TextStyleId = styleId.Value;
                        created.Add(ms.AppendEntity(txt));
                        tr.AddNewlyCreatedDBObject(txt, true);
                        AttachPipeXData(txt, xPayload, PlanPipeMetadata.RoleLabel);
                        labelCount++;
                    }
                }

                if (result.ExistingMainUpdates != null && result.ExistingMainUpdates.Count > 0 && existingXDataIds.Count > 0)
                {
                    foreach (PlanPipeExistingMainUpdate upd in result.ExistingMainUpdates)
                    {
                        if (upd == null
                            || upd.UpdatedWallPaths == null
                            || upd.UpdatedWallPaths.Count == 0
                            || string.IsNullOrWhiteSpace(upd.MainSourceHandle)
                            || targetHandles.Contains(upd.MainSourceHandle))
                            continue;

                        PlanPipeXDataMeta? preservedMeta = null;
                        int erasedMainWalls = 0;
                        foreach (ObjectId oldId in existingXDataIds)
                        {
                            if (erasedIds.Contains(oldId)) continue;
                            if (tr.GetObject(oldId, OpenMode.ForRead) is not Entity oldEnt || oldEnt.IsErased)
                                continue;
                            if (string.Equals(oldEnt.Handle.ToString(), upd.MainSourceHandle, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (!DrawingDataExtractor.TryReadPlanPipeXData(oldEnt, out PlanPipeXDataMeta? oldMeta, out string role)
                                || oldMeta == null
                                || !string.Equals(oldMeta.SourceHandle, upd.MainSourceHandle, StringComparison.OrdinalIgnoreCase))
                                continue;

                            if (preservedMeta == null)
                                preservedMeta = oldMeta;

                            if (string.Equals(role, PlanPipeMetadata.RoleWall, StringComparison.OrdinalIgnoreCase))
                            {
                                oldEnt.UpgradeOpen();
                                oldEnt.Erase();
                                erasedIds.Add(oldId);
                                erasedMainWalls++;
                            }
                        }

                        if (erasedMainWalls == 0 && preservedMeta == null)
                            continue;

                        PlanPipeServiceStyle mainStyle = PlanPipeDrawEngine.GetStyle(upd.Service);
                        ObjectId mainLayerId = EnsureLayer(mainStyle.LayerName, mainStyle.ColorIndex);
                        PlanPipeXDataMeta metaForWall = preservedMeta ?? new PlanPipeXDataMeta(
                            upd.Service,
                            upd.DiameterMm,
                            string.IsNullOrWhiteSpace(upd.PipeMaterial) ? PlanPipeMetadata.DefaultPipeMaterial : upd.PipeMaterial,
                            0.0,
                            0,
                            upd.MainSourceHandle);
                        string mainPayload = PlanPipeMetadata.FormatPayload(metaForWall);

                        foreach (PlanPipeWallPath wp in upd.UpdatedWallPaths)
                        {
                            if (wp.Vertices == null || wp.Vertices.Count < 2) continue;
                            AppendBulgedPoly(wp.Vertices, wp.IsClosed, mainLayerId, mainStyle.ColorIndex, mainPayload, PlanPipeMetadata.RoleWall);
                            wallCount++;
                        }
                        updatedMainCount++;
                    }
                }

                tr.Commit();
            }

            using (var readTr = db.TransactionManager.StartTransaction())
            {
                foreach (ObjectId id in created)
                {
                    if (readTr.GetObject(id, OpenMode.ForRead) is not Entity ent || ent.IsErased)
                        throw new InvalidOperationException("평면 관로 작도 후 일부 엔티티 다시 읽기 검증에 실패했습니다.");
                }
                readTr.Commit();
            }
        }

        return (wallCount, capCenterCount, flowArrowCount, mhCount, labelCount, replacedCount, updatedMainCount);
    }

        public static int UpdatePipeXData(
        Document doc,
        string sourceHandle,
        PlanPipeService? newService,
        int newDiameterMm,
        string newPipeMaterial)
    {
        if (doc?.Database == null || string.IsNullOrWhiteSpace(sourceHandle)) return 0;
        if (newDiameterMm < 50 || newDiameterMm > 5000) return 0;

        string resolvedMat = string.IsNullOrWhiteSpace(newPipeMaterial)
            ? PlanPipeMetadata.DefaultPipeMaterial
            : newPipeMaterial.Trim();

        int updated = 0;
        using (doc.LockDocument())
        {
            IReadOnlyList<ObjectId> matchedIds = DrawingDataExtractor.SelectObjectIdsByNativeFilter(
                doc,
                new SelectionFilter(new[]
                {
                    new TypedValue((int)DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName)
                }));
            if (matchedIds.Count == 0) return 0;

            Database db = doc.Database;
            using var tr = db.TransactionManager.StartTransaction();
            EnsureRegApp(tr, db, PlanPipeMetadata.XDataAppName);

            foreach (ObjectId id in matchedIds)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is not Entity ent || ent.IsErased)
                    continue;
                if (!DrawingDataExtractor.TryReadPlanPipeXData(ent, out PlanPipeXDataMeta? oldMeta, out string role)
                    || oldMeta == null
                    || !string.Equals(oldMeta.SourceHandle, sourceHandle, StringComparison.OrdinalIgnoreCase))
                    continue;

                var updatedMeta = new PlanPipeXDataMeta(
                    newService ?? oldMeta.Service,
                    newDiameterMm,
                    resolvedMat,
                    oldMeta.LengthM,
                    oldMeta.ManholeCount,
                    oldMeta.SourceHandle);
                string newPayload = PlanPipeMetadata.FormatPayload(updatedMeta);
                string preservedRole = string.IsNullOrWhiteSpace(role) ? PlanPipeMetadata.RoleCenter : role;

                ent.UpgradeOpen();
                using var rb = new ResultBuffer(
                    new TypedValue((int)DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName),
                    new TypedValue((int)DxfCode.ExtendedDataAsciiString, newPayload),
                    new TypedValue((int)DxfCode.ExtendedDataAsciiString, preservedRole));
                ent.XData = rb;
                updated++;
            }

            tr.Commit();
        }
        return updated;
    }

        public static (int Lines, int Texts) DrawQuantityTable(
        Document doc,
        PlanPipeQuantityTable table,
        double originX,
        double originY,
        double textHeight = 2.0)
    {
        if (doc == null) throw new ArgumentNullException(nameof(doc));
        if (table == null) throw new ArgumentNullException(nameof(table));
        if (table.GridRows.Count == 0) return (0, 0);

        double th = textHeight > 0.2 ? textHeight : 2.0;
        double[] colW = PlanPipeMetadata.ComputeQuantityTableColumnWidths(th);
        double totalW = 0.0;
        foreach (double w in colW) totalW += w;

        double rowH = th * 2.4;
        int totalRows = 1 + table.GridRows.Count;
        double gridH = totalRows * rowH;
        double topY = originY + gridH;

        int lineCount = 0;
        int textCount = 0;
        var created = new List<ObjectId>();

        using (doc.LockDocument())
        {
            Database db = doc.Database;
            db.TileMode = true;

            using (var tr = db.TransactionManager.StartTransaction())
            {
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                ObjectId tableLayerId;
                if (lt.Has(PlanPipeMetadata.QuantityTableLayerName))
                {
                    tableLayerId = lt[PlanPipeMetadata.QuantityTableLayerName];
                }
                else
                {
                    lt.UpgradeOpen();
                    var rec = new LayerTableRecord
                    {
                        Name = PlanPipeMetadata.QuantityTableLayerName,
                        Color = Color.FromColorIndex(ColorMethod.ByAci, 7),
                        IsPlottable = true
                    };
                    tableLayerId = lt.Add(rec);
                    tr.AddNewlyCreatedDBObject(rec, true);
                }

                var ms = (BlockTableRecord)tr.GetObject(
                    SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                ObjectId? styleId = CadTextStyle.Resolve(tr, db, ensureKoreanFallback: true);

                void AddLine(double x1, double y1, double x2, double y2, short aci)
                {
                    var ln = new Line(new Point3d(x1, y1, 0.0), new Point3d(x2, y2, 0.0));
                    ln.SetDatabaseDefaults(db);
                    ln.LayerId = tableLayerId;
                    ln.ColorIndex = aci;
                    created.Add(ms.AppendEntity(ln));
                    tr.AddNewlyCreatedDBObject(ln, true);
                    lineCount++;
                }

                void AddCenteredText(double cx, double cy, string content, double h, short aci)
                {
                    var pt = new Point3d(cx, cy, 0.0);
                    var txt = new DBText();
                    txt.SetDatabaseDefaults(db);
                    txt.LayerId = tableLayerId;
                    txt.ColorIndex = aci;
                    txt.Position = pt;
                    txt.TextString = content ?? string.Empty;
                    txt.Height = h;
                    txt.HorizontalMode = TextHorizontalMode.TextCenter;
                    txt.VerticalMode = TextVerticalMode.TextVerticalMid;
                    txt.AlignmentPoint = pt;
                    if (styleId.HasValue) txt.TextStyleId = styleId.Value;
                    created.Add(ms.AppendEntity(txt));
                    tr.AddNewlyCreatedDBObject(txt, true);
                    textCount++;
                }

                AddCenteredText(originX + totalW * 0.5, topY + rowH * 0.65, "관로 수량 집계표", th * 1.35, 4);

                for (int r = 0; r <= totalRows; r++)
                {
                    double y = topY - r * rowH;
                    short color = (r == 0 || r == 1 || r == totalRows) ? (short)4 : (short)7;
                    AddLine(originX, y, originX + totalW, y, color);
                }

                double curX = originX;
                for (int c = 0; c <= colW.Length; c++)
                {
                    short color = (c == 0 || c == colW.Length) ? (short)4 : (short)7;
                    AddLine(curX, topY, curX, originY, color);
                    if (c < colW.Length) curX += colW[c];
                }

                for (int r = 0; r < totalRows; r++)
                {
                    IReadOnlyList<string> rowCells = r == 0 ? table.Headers : table.GridRows[r - 1];
                    double cy = topY - (r + 0.5) * rowH;
                    short txtColor = r == 0 ? (short)4 : (r == totalRows - 1 ? (short)2 : (short)7);
                    double cellX = originX;
                    for (int c = 0; c < colW.Length && c < rowCells.Count; c++)
                    {
                        AddCenteredText(cellX + colW[c] * 0.5, cy, rowCells[c], th, txtColor);
                        cellX += colW[c];
                    }
                }

                if (table.ManholeSummary != null && table.ManholeSummary.Count > 0)
                {
                    string mhSummaryText = "표준 맨홀 호수별 집계: "
                        + string.Join(" · ", table.ManholeSummary.Select(m => $"{m.SpecLabel} {m.Count}개소"))
                        + $" (총 {table.GrandTotalManholes}개소)";
                    AddCenteredText(originX + totalW * 0.5, originY - rowH * 0.75, mhSummaryText, th * 0.9, 3);
                }

                tr.Commit();
            }

            using (var readTr = db.TransactionManager.StartTransaction())
            {
                foreach (ObjectId id in created)
                {
                    if (readTr.GetObject(id, OpenMode.ForRead) is not Entity ent || ent.IsErased)
                        throw new InvalidOperationException("관로 수량 집계표 작도 후 다시 읽기 검증에 실패했습니다.");
                }
                readTr.Commit();
            }
        }

        return (lineCount, textCount);
    }

    private static void EnsureRegApp(Transaction tr, Database db, string appName)
    {
        var rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
        if (rat.Has(appName)) return;
        rat.UpgradeOpen();
        var rec = new RegAppTableRecord { Name = appName };
        rat.Add(rec);
        tr.AddNewlyCreatedDBObject(rec, true);
    }
}
