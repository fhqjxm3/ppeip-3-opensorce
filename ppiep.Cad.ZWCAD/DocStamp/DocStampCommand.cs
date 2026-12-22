using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using DocStamp.Core;
using LocalErrorLog = ppiep.Core.LocalErrorLog;
using DocStamp.Gui;
using ppiep.Gui;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Geometry;
using ZwSoft.ZwCAD.Runtime;
using ZwSoft.ZwCAD.Windows;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwColor = ZwSoft.ZwCAD.Colors.Color;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.DocStampCommand))]

namespace ppiep.Cad.ZWCAD;

public sealed class DocStampCommand
{
    private static PaletteSet? _palette;
    private static DocPaletteControl? _control;
    private static StampPayload? _pendingPayload;

        public static void ShowOnStartup()
    {
        EnsurePalette();
        if (_palette != null)
        {
            _palette.Dock = DockSides.Right;
            _palette.Visible = true;
        }
    }

    private static void EnsurePalette()
    {
        if (_palette != null && _control != null)
        {
            return;
        }

        bool darkUi = HostTheme.IsDark(HostTheme.RibbonBackground(ZwSoft.Windows.ComponentManager.Ribbon));
        _control = new DocPaletteControl(darkUi);
        _control.SetHostName("ZWCAD");
        _control.StampRequested += OnStampRequested;
        _control.RequestActiveDrawingFolder = () => DrawingDataExtractor.GetDrawingDirectory(ZwApp.DocumentManager.MdiActiveDocument);

        _palette = new PaletteSet("독스탬프 (DOCStamp)");
        _palette.AddVisual("독스탬프", _control);
        _palette.Dock = DockSides.Right;
        _palette.DockEnabled = DockSides.Left | DockSides.Right;
        _palette.Style = PaletteSetStyles.ShowCloseButton | PaletteSetStyles.Snappable;
        _palette.Size = new Size(340, 640);
        _palette.MinimumSize = new Size(280, 420);
        _palette.KeepFocus = false;

        _control.SetFolder(ResolveInitialFolder());
    }

    [CommandMethod("DCSP")]
    [CommandMethod("DOCVIEW")]
    public void ShowViewer()
    {
        Document? doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;

        ShowOnStartup();
        doc.Editor.WriteMessage("\n[독스탬프(DOCStamp)] 우측 팔레트 열림 (DCSP)");
    }

    [CommandMethod("DOCLAYERS")]
    public void CreateDocLayers()
    {
        Document? doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;

        using (doc.LockDocument())
        using (var tr = doc.Database.TransactionManager.StartTransaction())
        {
            EnsureLayer(tr, doc.Database, StampNaming.LayerForMode(StampMode.Table));
            EnsureLayer(tr, doc.Database, StampNaming.LayerForMode(StampMode.Vector));
            EnsureLayer(tr, doc.Database, StampNaming.LayerForMode(StampMode.Image));
            tr.Commit();
        }

        doc.Editor.WriteMessage("\n[독스탬프(DOCStamp)] DOC_TABLE / DOC_VECTOR / DOC_IMAGE 레이어를 생성·확인했습니다.");
    }

    [CommandMethod("_DOCSTAMP_PLACE")]
    public void PlacePendingStamp()
    {
        StampPayload? payload = _pendingPayload;
        _pendingPayload = null;
        if (payload == null) return;

        Document? doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;

        Editor ed = doc.Editor;
        Database db = doc.Database;

        var ppo = new PromptPointOptions("\n[독스탬프(DOCStamp)] 삽입점 지정 (Enter=원점 0,0): ")
        {
            AllowNone = true,
        };
        Point3d insPt;
        if (payload.HasInsertionPoint)
        {
            insPt = new Point3d(payload.InsertionX!.Value, payload.InsertionY!.Value, 0);
            ed.WriteMessage("\n[독스탬프(DOCStamp)] GUI 삽입점 사용: {0:0.###},{1:0.###}",
                payload.InsertionX, payload.InsertionY);
        }
        else
        {
            _control?.SetStatus("삽입점을 도면에서 마우스로 클릭하세요 (Enter=원점 0,0, Esc=취소)");
            ed.WriteMessage("\n[독스탬프(DOCStamp)] 삽입점을 도면에서 클릭하거나 Enter(원점)를 누르세요.");
            PromptPointResult ppr = ed.GetPoint(ppo);
            if (ppr.Status == PromptStatus.OK)
            {
                insPt = ppr.Value;
            }
            else if (ppr.Status == PromptStatus.None)
            {
                insPt = Point3d.Origin;
            }
            else
            {
                _control?.SetStatus("배치 취소됨");
                ed.WriteMessage("\n[독스탬프(DOCStamp)] 배치가 취소되었습니다.");
                return;
            }
        }

        string layer = StampNaming.Sanitize(payload.LayerName);
        if (layer.Length == 0) layer = StampNaming.LayerForMode(payload.Mode);

        try
        {
            string entityLabel;
            string handleHex;

            using (doc.LockDocument())
            using (var tr = db.TransactionManager.StartTransaction())
            {
                ObjectId layerId = EnsureLayer(tr, db, layer);
                ObjectId? styleId = CadTextStyle.Resolve(tr, db, ensureKoreanFallback: true);
                var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);

                if (payload.Mode == StampMode.Image && !string.IsNullOrWhiteSpace(payload.ImagePath) && File.Exists(payload.ImagePath))
                {
                    double targetWidthMm = payload.LayerName.StartsWith("DOC_IMAGE_", StringComparison.OrdinalIgnoreCase)
                        ? 60.0
                        : 210.0;
                    ObjectId id = InsertRasterImage(tr, db, ms, payload.ImagePath!, insPt, layerId, targetWidthMm);
                    entityLabel = "IMAGE";
                    handleHex = id.Handle.ToString();
                }
                else if (payload.Mode == StampMode.Table && payload.Table != null && payload.Table.RowCount > 0)
                {
                    ObjectId id = InsertTable(tr, db, ms, payload.Table, insPt, layerId, styleId, payload.PreserveFormatting, payload.TableScaleMultiplier,
                        warn: msg => doc?.Editor.WriteMessage("\n빠이프: " + msg + "\n"));
                    entityLabel = "ACAD_TABLE";
                    handleHex = id.Handle.ToString();
                }
                else if (payload.Mode == StampMode.Vector && payload.VectorStamp != null && payload.VectorStamp.Runs.Count > 0)
                {
                    ObjectId id = InsertVectorStampBlock(tr, db, ms, payload.VectorStamp, insPt, layerId);
                    entityLabel = "CAD_STAMP(BLOCK)";
                    handleHex = id.Handle.ToString();
                }
                else
                {
                    string text = !string.IsNullOrWhiteSpace(payload.PlainText) ? payload.PlainText : payload.Description;
                    ObjectId id = InsertMText(db, ms, tr, text, insPt, layerId, styleId, payload.TableScaleMultiplier);
                    entityLabel = "MTEXT";
                    handleHex = id.Handle.ToString();
                }

                tr.Commit();
            }

            string msg = $"{entityLabel} 삽입 완료 → 레이어 {layer} (#{handleHex})";
            _control?.SetStatus(msg);
            ed.WriteMessage("\n[독스탬프(DOCStamp)] {0} — {1}", payload.Description, msg);

            try { EnsureInsertionVisible(ed, db, handleHex); }
            catch {  }
        }
        catch (System.Exception ex)
        {
            _control?.SetStatus("삽입 실패: " + ex.Message);
            ed.WriteMessage("\n[독스탬프(DOCStamp)] 삽입 실패: {0}", ex.Message);
        }
    }

    private static void OnStampRequested(object? sender, StampPayload payload)
    {
        Document? doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null || _control == null) return;

        _pendingPayload = payload;
        SyncClipboardBestEffort(payload);

        doc.SendStringToExecute("_DOCSTAMP_PLACE\n", true, false, false);
        _control.SetStatus("도면에서 삽입점을 클릭하세요 (Enter=원점) — " + payload.Description);
    }

    private static void SyncClipboardBestEffort(StampPayload payload)
    {
        if (payload.Mode == StampMode.Image) return;

        try
        {
            var data = new System.Windows.DataObject();
            if (!string.IsNullOrEmpty(payload.PlainText))
            {
                data.SetData(System.Windows.DataFormats.UnicodeText, payload.PlainText);
            }

            if (!string.IsNullOrEmpty(payload.Text))
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(payload.Text);
                data.SetData(ClipboardPayload.FormatHtml, new MemoryStream(utf8));
            }

            System.Windows.Clipboard.SetDataObject(data, true);
        }
        catch (System.Exception)
        {
        }
    }

        private static void EnsureInsertionVisible(Editor ed, Database db, string handleHex)
    {
        if (!db.TryGetObjectId(new Handle(Convert.ToInt64(handleHex, 16)), out ObjectId nid)) return;
        Extents3d ext;
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var ent = (Entity)tr.GetObject(nid, OpenMode.ForRead);
            ext = ent.GeometricExtents;
            tr.Commit();
        }

        using var view = ed.GetCurrentView();
        double halfW = view.Width / 2.0;
        double halfH = view.Height / 2.0;
        Point2d c = view.CenterPoint;
        double visibleBottom = c.Y - halfH + view.Height * 0.08;
        bool inside = ext.MinPoint.X >= c.X - halfW && ext.MaxPoint.X <= c.X + halfW
                   && ext.MinPoint.Y >= visibleBottom && ext.MaxPoint.Y <= c.Y + halfH;
        if (inside) return;

        double entityWidth = Math.Max(ext.MaxPoint.X - ext.MinPoint.X, 0.0);
        double entityHeight = Math.Max(ext.MaxPoint.Y - ext.MinPoint.Y, 0.0);
        double aspect = view.Height / view.Width;
        double width = Math.Max(view.Width,
            Math.Max(Math.Max(entityWidth * 1.2, 1.0), Math.Max(entityHeight * 1.25, 1.0) / aspect));
        double height = width * aspect;
        double padX = entityWidth * 0.05;
        double padY = entityHeight * 0.05;
        double minCenterX = ext.MaxPoint.X + padX - width / 2.0;
        double maxCenterX = ext.MinPoint.X - padX + width / 2.0;
        double minCenterY = ext.MaxPoint.Y + padY - height / 2.0;
        double maxCenterY = ext.MinPoint.Y - padY + height * 0.42;
        double centerX = Math.Max(minCenterX, Math.Min(maxCenterX, c.X));
        double centerY = Math.Max(minCenterY, Math.Min(maxCenterY, c.Y));
        using var target = new ViewTableRecord
        {
            CenterPoint = new Point2d(centerX, centerY),
            Width = width,
            Height = height,
        };
        ed.SetCurrentView(target);
        ed.WriteMessage("\n[독스탬프(DOCStamp)] 삽입한 객체 전체가 보이도록 뷰를 조정했습니다.");
    }

    private static ObjectId EnsureLayer(Transaction tr, Database db, string layerName)
    {
        var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
        if (lt.Has(layerName)) return lt[layerName];

        if (!lt.IsWriteEnabled) lt.UpgradeOpen();
        var rec = new LayerTableRecord
        {
            Name = layerName,
            IsPlottable = true,
        };
        ObjectId id = lt.Add(rec);
        tr.AddNewlyCreatedDBObject(rec, true);
        return id;
    }

    private static ObjectId InsertTable(
        Transaction tr,
        Database db,
        BlockTableRecord ms,
        TableData data,
        Point3d insPt,
        ObjectId layerId,
        ObjectId? styleId,
        bool preserveFormatting = true,
        double scale = 1.0,
        Action<string>? warn = null)
    {
        int rows = Math.Max(1, Math.Min(data.RowCount, 250));
        double s = double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0 ? 1.0 : scale;
        int cols = Math.Max(1, Math.Min(data.ColumnCount, 64));

        var tbl = new Table();
        tbl.SetDatabaseDefaults(db);
        tbl.TableStyle = db.Tablestyle;
        tbl.Position = insPt;
        tbl.LayerId = layerId;
        tbl.SetSize(rows, cols);

        UnmergeWholeTable(tbl, rows, cols, warn);

        double[] colWidths = DocStampLayout.ComputeColumnWidths(data, scale: s);
        double[] rowHeights = DocStampLayout.ComputeRowHeights(data, colWidths, scale: s);

        for (int c = 0; c < cols; c++)
        {
            tbl.Columns[c].Width = c < colWidths.Length ? colWidths[c] : 36.0 * s;
        }

        for (int r = 0; r < rows; r++)
        {
            tbl.Rows[r].Height = r < rowHeights.Length ? rowHeights[r] : 9.0 * s;
        }

        bool[,] covered = new bool[rows, cols];
        if (preserveFormatting)
        {
            List<TableMergeRange> applied = ApplyMerges(tbl, TableMergePlanner.Plan(data.Merges, rows, cols), warn);
            covered = TableMergePlanner.CoveredMask(applied, rows, cols);
        }

        for (int r = 0; r < rows; r++)
        {
            var srcRow = data.Rows[r];
            for (int c = 0; c < cols; c++)
            {
                if (covered[r, c])
                {
                    continue;
                }

                Cell cell = tbl.Cells[r, c];
                string val = c < srcRow.Count ? (srcRow[c] ?? string.Empty) : string.Empty;
                cell.TextString = val;

                TableCellStyle? style = null;
                if (preserveFormatting && data.CellStyles.TryGetValue((r, c), out TableCellStyle found))
                {
                    style = found;
                }

                double height = (r == 0 ? 3.0 : 2.5) * s;
                if (style != null && style.Bold)
                {
                    height *= 1.06;
                }

                cell.TextHeight = height;
                cell.Alignment = preserveFormatting ? AlignOf(style?.Align ?? TableCellAlign.Default) : CellAlignment.MiddleCenter;

                if (preserveFormatting)
                {
                    uint? fillRgb = style?.FillRgb;
                    if (fillRgb is null && r == 0)
                    {
                        fillRgb = CadHeaderFillRgb;
                    }

                    if (fillRgb is uint background)
                    {
                        cell.BackgroundColor = ToZwColor(background);
                        uint? preferredText = style?.TextRgb;
                        cell.ContentColor = ToZwColor(TableTextContrast.ReadableTextRgb(background, preferredText));
                    }
                    else
                    {
                        cell.IsBackgroundColorNone = true;
                        uint? preferredText = style?.TextRgb;
                        if (preferredText is uint pt
                            && TableTextContrast.Ratio(pt, 0x212830u) >= 4.5
                            && TableTextContrast.Ratio(pt, 0xFFFFFFu) >= 3.0)
                        {
                            cell.ContentColor = ToZwColor(pt);
                        }
                        else
                        {
                            cell.ContentColor = ZwColor.FromColorIndex(ZwSoft.ZwCAD.Colors.ColorMethod.ByLayer, 256);
                        }
                    }
                }
                else
                {
                    cell.IsBackgroundColorNone = true;
                    cell.ContentColor = ZwColor.FromColorIndex(ZwSoft.ZwCAD.Colors.ColorMethod.ByLayer, 256);
                }

                if (styleId.HasValue)
                {
                    cell.TextStyleId = styleId.Value;
                }
            }
        }

        tbl.GenerateLayout();
        ObjectId id = ms.AppendEntity(tbl);
        tr.AddNewlyCreatedDBObject(tbl, true);
        return id;
    }

        private const uint CadHeaderFillRgb = 0xE6ECF5u;

        private static void UnmergeWholeTable(Table tbl, int rows, int cols, Action<string>? warn)
    {
        try
        {
            tbl.UnmergeCells(CellRange.Create(tbl, 0, 0, rows - 1, cols - 1));
        }
        catch (System.Exception ex)
        {
            LocalErrorLog.Record("DocStamp.InsertTable.UnmergeWholeTable", ex, $"rows={rows} cols={cols}");
            warn?.Invoke("표 병합 해제에 실패했습니다(" + ex.GetType().Name + "). 일부 칸이 병합된 채 삽입될 수 있습니다. 로그 폴더: " + LocalErrorLog.DefaultDirectory);
        }
    }

        private static List<TableMergeRange> ApplyMerges(Table tbl, IReadOnlyList<TableMergeRange> planned, Action<string>? warn)
    {
        var applied = new List<TableMergeRange>(planned.Count);
        foreach (TableMergeRange m in planned)
        {
            try
            {
                tbl.MergeCells(CellRange.Create(tbl, m.StartRow, m.StartCol, m.EndRow, m.EndCol));
                applied.Add(m);
            }
            catch (System.Exception ex)
            {
                LocalErrorLog.Record("DocStamp.InsertTable.MergeCells", ex,
                    $"range={m.StartRow},{m.StartCol}-{m.EndRow},{m.EndCol}");
                warn?.Invoke($"병합 {m.StartRow + 1}행 {m.StartCol + 1}열 영역({ex.GetType().Name})을 적용하지 못해 병합 없이 삽입합니다.");
            }
        }

        return applied;
    }

    private static CellAlignment AlignOf(TableCellAlign align)
    {
        switch (align)
        {
            case TableCellAlign.Left:
                return CellAlignment.MiddleLeft;
            case TableCellAlign.Right:
                return CellAlignment.MiddleRight;
            default:
                return CellAlignment.MiddleCenter;
        }
    }

    private static ZwColor ToZwColor(uint rgb)
    {
        return ZwColor.FromRgb((byte)((rgb >> 16) & 0xFFu), (byte)((rgb >> 8) & 0xFFu), (byte)(rgb & 0xFFu));
    }

        private static string ResolveInitialFolder()
    {
        try
        {
            string? drawingDir = DrawingDataExtractor.GetDrawingDirectory(ZwApp.DocumentManager.MdiActiveDocument);
            if (!string.IsNullOrWhiteSpace(drawingDir)
                && Directory.Exists(drawingDir)
                && DocumentProbe.ListDocuments(drawingDir!, false).Count > 0)
            {
                return drawingDir!;
            }
        }
        catch (System.Exception)
        {
        }

        return DocStampSamples.EnsureExtracted();
    }

    private static ObjectId InsertMText(
        Database db,
        BlockTableRecord ms,
        Transaction tr,
        string rawText,
        Point3d insPt,
        ObjectId layerId,
        ObjectId? styleId,
        double scale = 1.0)
    {
        double s = double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0 ? 1.0 : scale;
        double boxWidth = DocStampLayout.ComputeMTextBoxWidth(rawText, s);

        var mt = new MText();
        mt.SetDatabaseDefaults(db);
        mt.Location = insPt;
        mt.LayerId = layerId;
        mt.TextHeight = 3.5 * s;
        mt.Width = boxWidth;
        mt.LineSpacingFactor = 1.15;
        mt.Attachment = AttachmentPoint.TopLeft;
        if (styleId.HasValue)
        {
            mt.TextStyleId = styleId.Value;
        }

        mt.Contents = DocStampLayout.EscapeMText(rawText);

        ObjectId id = ms.AppendEntity(mt);
        tr.AddNewlyCreatedDBObject(mt, true);
        return id;
    }

    private static ObjectId InsertVectorStampBlock(
        Transaction tr,
        Database db,
        BlockTableRecord ms,
        VectorStampData stamp,
        Point3d insPt,
        ObjectId layerId)
    {
        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForWrite);
        string cleaned = ExtractAsciiAlphaNum(stamp.BlockNameHint);
        string baseName = cleaned.Length > 0 ? "DOCSTAMP_BLK_" + cleaned : "DOCSTAMP_BLK";
        string blockName = baseName;
        int n = 1;
        while (bt.Has(blockName))
        {
            blockName = $"{baseName}_{n++}";
        }

        var btr = new BlockTableRecord { Name = blockName };
        ObjectId btrId = bt.Add(btr);
        tr.AddNewlyCreatedDBObject(btr, true);

        foreach (VectorRun run in stamp.Runs)
        {
            var pl = new Polyline();
            pl.SetDatabaseDefaults(db);
            pl.LayerId = layerId;
            pl.Color = ZwColor.FromRgb(run.R, run.G, run.B);
            pl.AddVertexAt(0, new Point2d(run.X0, run.Y), 0.0, run.Height, run.Height);
            pl.AddVertexAt(1, new Point2d(run.X1, run.Y), 0.0, run.Height, run.Height);
            btr.AppendEntity(pl);
            tr.AddNewlyCreatedDBObject(pl, true);
        }

        var br = new BlockReference(insPt, btrId);
        br.SetDatabaseDefaults(db);
        br.LayerId = layerId;
        ObjectId id = ms.AppendEntity(br);
        tr.AddNewlyCreatedDBObject(br, true);
        return id;
    }

    private static ObjectId InsertRasterImage(
        Transaction tr,
        Database db,
        BlockTableRecord ms,
        string imagePath,
        Point3d insPt,
        ObjectId layerId,
        double targetWidthMm = 210.0)
    {
        string stage = "init";
        try
        {
            stage = "ensure-image-dict";
            const string imageDictKey = "ACAD_IMAGE_DICT";
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            ObjectId dictId;
            if (nod.Contains(imageDictKey))
            {
                dictId = nod.GetAt(imageDictKey);
            }
            else
            {
                nod.UpgradeOpen();
                var newDict = new DBDictionary();
                dictId = nod.SetAt(imageDictKey, newDict);
                tr.AddNewlyCreatedDBObject(newDict, true);
            }

            stage = "open-image-dict";
            var dict = (DBDictionary)tr.GetObject(dictId, OpenMode.ForWrite);

            stage = "dict-setat";
            var def = new RasterImageDef { SourceFileName = imagePath };
            string name = BuildUniqueImageDictKey(dict, imagePath);
            ObjectId defId = dict.SetAt(name, def);
            tr.AddNewlyCreatedDBObject(def, true);

            stage = "load-def";
            def.Load();

            stage = "compute-size";
            double pw = def.Size.X > 0 ? def.Size.X : 1.0;
            double ph = def.Size.Y > 0 ? def.Size.Y : 1.0;
            var (w, h) = DocStampLayout.ComputeImageModelSize((int)Math.Round(pw), (int)Math.Round(ph), targetWidthMm);

            stage = "create-raster-image";
            var img = new RasterImage();
            img.SetDatabaseDefaults(db);
            img.ImageDefId = defId;
            img.LayerId = layerId;
            img.Orientation = new CoordinateSystem3d(
                insPt,
                new Vector3d(w, 0, 0),
                new Vector3d(0, h, 0));
            img.ShowImage = true;

            stage = "append-entity";
            ObjectId id = ms.AppendEntity(img);
            tr.AddNewlyCreatedDBObject(img, true);

            stage = "associate-reactor";
            try
            {
                RasterImage.EnableReactors(true);
                img.AssociateRasterDef(def);
            }
            catch (System.Exception)
            {
            }

            return id;
        }
        catch (System.Exception ex)
        {
            throw new InvalidOperationException($"[{stage}] {ex.Message}", ex);
        }
    }

    private static string BuildUniqueImageDictKey(DBDictionary dict, string imagePath)
    {
        string cleaned = ExtractAsciiAlphaNum(Path.GetFileNameWithoutExtension(imagePath));
        string baseKey = cleaned.Length > 0 ? "DOCSTAMP_IMG_" + cleaned : "DOCSTAMP_IMG";
        if (!dict.Contains(baseKey)) return baseKey;

        int n = 1;
        while (dict.Contains($"{baseKey}_{n}")) n++;
        return $"{baseKey}_{n}";
    }

    private static string ExtractAsciiAlphaNum(string? raw, int maxLen = 32)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new System.Text.StringBuilder(maxLen);
        foreach (char ch in raw!)
        {
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_')
            {
                sb.Append(ch);
            }
        }

        string cleaned = sb.ToString().Trim('_');
        return cleaned.Length > maxLen ? cleaned.Substring(0, maxLen).Trim('_') : cleaned;
    }
}
