using System;
using System.Collections.Generic;
using System.IO;
using ppiep.Core;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices;
using ZwDb = ZwSoft.ZwCAD.DatabaseServices;
using ZwEd = ZwSoft.ZwCAD.EditorInput;
using ZwGe = ZwSoft.ZwCAD.Geometry;

namespace ppiep.Cad.ZWCAD;

internal static class DrawingDataExtractor
{
    public const int MaxScanEntities = 2000;
    public const int MaxExtractedObstacles = 200;

    public static string? GetDrawingDirectory(ZwApp.Document? doc)
    {
        if (doc == null) return null;
        try
        {
            string? name = doc.Name;
            if (string.IsNullOrWhiteSpace(name)) return null;
            string? dir = Path.GetDirectoryName(name);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && (File.Exists(name) || Path.IsPathRooted(name)))
                return dir;
        }
        catch
        {
        }
        return null;
    }

    public static bool TryReadPlanPipeXData(ZwDb.Entity? ent, out PlanPipeXDataMeta? meta, out string role)
    {
        meta = null;
        role = string.Empty;
        if (ent == null) return false;
        try
        {
            using ZwDb.ResultBuffer? rb = ent.GetXDataForApplication(PlanPipeMetadata.XDataAppName);
            if (rb == null) return false;
            var strings = new List<string>();
            foreach (ZwDb.TypedValue tv in rb)
            {
                if (tv.TypeCode == (int)ZwDb.DxfCode.ExtendedDataAsciiString && tv.Value is string s)
                    strings.Add(s);
            }
            if (strings.Count == 0) return false;
            if (!PlanPipeMetadata.TryParsePayload(strings[0], out PlanPipeXDataMeta? parsed) || parsed == null)
                return false;
            meta = parsed;
            role = strings.Count >= 2 ? strings[1] : PlanPipeMetadata.RoleCenter;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<ZwDb.ObjectId> SelectObjectIdsByNativeFilter(
        ZwApp.Document? doc,
        ZwEd.SelectionFilter filter,
        int maxCount = 50000)
    {
        if (doc?.Editor == null || filter == null || maxCount <= 0)
            return Array.Empty<ZwDb.ObjectId>();

        try
        {
            ZwEd.PromptSelectionResult res = doc.Editor.SelectAll(filter);
            if (res.Status != ZwEd.PromptStatus.OK || res.Value == null)
                return Array.Empty<ZwDb.ObjectId>();

            ZwDb.ObjectId[] allIds = res.Value.GetObjectIds();
            if (allIds == null || allIds.Length == 0)
                return Array.Empty<ZwDb.ObjectId>();

            if (allIds.Length <= maxCount)
                return allIds;

            var slice = new ZwDb.ObjectId[maxCount];
            Array.Copy(allIds, slice, maxCount);
            return slice;
        }
        catch
        {
            return Array.Empty<ZwDb.ObjectId>();
        }
    }

    public static int CountFrozenPlanPipeLayers(ZwDb.Database? db)
    {
        if (db == null) return 0;
        try
        {
            int frozen = 0;
            using var tr = db.TransactionManager.StartTransaction();
            var lt = (ZwDb.LayerTable)tr.GetObject(db.LayerTableId, ZwDb.OpenMode.ForRead);
            foreach (ZwDb.ObjectId lid in lt)
            {
                if (tr.GetObject(lid, ZwDb.OpenMode.ForRead) is ZwDb.LayerTableRecord rec
                    && !string.IsNullOrEmpty(rec.Name)
                    && rec.Name.StartsWith("PPIEP_PIPE_", StringComparison.OrdinalIgnoreCase)
                    && rec.IsFrozen)
                {
                    frozen++;
                }
            }
            tr.Commit();
            return frozen;
        }
        catch
        {
            return 0;
        }
    }

    public static bool IsSmallDrawing(ZwDb.BlockTableRecord ms, int limit = MaxScanEntities)
    {
        if (ms == null) return false;
        int count = 0;
        foreach (ZwDb.ObjectId _ in ms)
        {
            if (++count > limit) return false;
        }
        return true;
    }

    public static IReadOnlyList<ZwDb.ObjectId> TrySelectAllFilteredWithGuard(
        ZwApp.Document? doc,
        ZwEd.SelectionFilter filter,
        int maxReturn,
        int largeDrawingThreshold,
        out int totalMatched,
        out bool isLargeDrawing)
    {
        totalMatched = 0;
        isLargeDrawing = false;
        if (doc?.Editor == null || filter == null || maxReturn <= 0)
            return Array.Empty<ZwDb.ObjectId>();

        try
        {
            ZwEd.PromptSelectionResult res = doc.Editor.SelectAll(filter);
            if (res.Status != ZwEd.PromptStatus.OK || res.Value == null)
                return Array.Empty<ZwDb.ObjectId>();

            ZwDb.ObjectId[] allIds = res.Value.GetObjectIds();
            if (allIds == null || allIds.Length == 0)
                return Array.Empty<ZwDb.ObjectId>();

            totalMatched = allIds.Length;
            isLargeDrawing = totalMatched > largeDrawingThreshold;
            if (allIds.Length <= maxReturn)
                return allIds;

            var slice = new ZwDb.ObjectId[maxReturn];
            Array.Copy(allIds, slice, maxReturn);
            return slice;
        }
        catch
        {
            totalMatched = 0;
            isLargeDrawing = false;
            return Array.Empty<ZwDb.ObjectId>();
        }
    }

    public static IReadOnlyList<PlanPipeXDataMeta> ScanDrawingPlanPipes(ZwApp.Document? doc)
        => ScanDrawingPlanPipesWithMeta(doc, out _);

    public static IReadOnlyList<PlanPipeXDataMeta> ScanDrawingPlanPipesWithMeta(ZwApp.Document? doc, out int frozenLayers)
    {
        frozenLayers = 0;
        if (doc?.Database == null) return Array.Empty<PlanPipeXDataMeta>();
        try
        {
            var xFilter = new ZwEd.SelectionFilter(new[]
            {
                new ZwDb.TypedValue((int)ZwDb.DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName)
            });
            IReadOnlyList<ZwDb.ObjectId> matchedIds = SelectObjectIdsByNativeFilter(doc, xFilter);
            frozenLayers = CountFrozenPlanPipeLayers(doc.Database);
            if (matchedIds.Count == 0) return Array.Empty<PlanPipeXDataMeta>();

            var centers = new List<PlanPipeXDataMeta>();
            var centerKeys = new HashSet<string>(StringComparer.Ordinal);
            var wallFallbacks = new List<PlanPipeXDataMeta>();
            var wallKeys = new HashSet<string>(StringComparer.Ordinal);

            using var tr = doc.Database.TransactionManager.StartTransaction();
            foreach (ZwDb.ObjectId id in matchedIds)
            {
                if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent || ent.IsErased) continue;
                if (!TryReadPlanPipeXData(ent, out PlanPipeXDataMeta? meta, out string role) || meta == null)
                    continue;

                string dedupKey = $"{meta.SourceHandle}|{meta.Service}|{meta.DiameterMm}|{meta.LengthM:0.###}";
                if (string.Equals(role, PlanPipeMetadata.RoleCenter, StringComparison.OrdinalIgnoreCase))
                {
                    if (centerKeys.Add(dedupKey))
                        centers.Add(meta);
                }
                else if (string.Equals(role, PlanPipeMetadata.RoleWall, StringComparison.OrdinalIgnoreCase))
                {
                    if (wallKeys.Add(dedupKey))
                        wallFallbacks.Add(meta);
                }
            }
            tr.Commit();

            if (centers.Count > 0)
            {
                foreach (var w in wallFallbacks)
                {
                    string key = $"{w.SourceHandle}|{w.Service}|{w.DiameterMm}|{w.LengthM:0.###}";
                    if (centerKeys.Add(key))
                        centers.Add(w);
                }
                return centers;
            }
            return wallFallbacks;
        }
        catch
        {
            return Array.Empty<PlanPipeXDataMeta>();
        }
    }

    public static IReadOnlyList<PlanPipeExistingMain> ScanExistingPlanPipeMains(ZwApp.Document? doc)
    {
        if (doc?.Database == null) return Array.Empty<PlanPipeExistingMain>();
        try
        {
            var xFilter = new ZwEd.SelectionFilter(new[]
            {
                new ZwDb.TypedValue((int)ZwDb.DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName)
            });
            IReadOnlyList<ZwDb.ObjectId> matchedIds = SelectObjectIdsByNativeFilter(doc, xFilter);
            if (matchedIds.Count == 0) return Array.Empty<PlanPipeExistingMain>();

            var mains = new List<PlanPipeExistingMain>();
            var seenHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using var tr = doc.Database.TransactionManager.StartTransaction();
            foreach (ZwDb.ObjectId id in matchedIds)
            {
                if (mains.Count >= 200) break;
                if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Polyline pl || pl.IsErased || pl.NumberOfVertices < 2)
                    continue;
                if (!TryReadPlanPipeXData(pl, out PlanPipeXDataMeta? xMeta, out string role) || xMeta == null)
                    continue;
                if (!string.Equals(role, PlanPipeMetadata.RoleCenter, StringComparison.OrdinalIgnoreCase))
                    continue;

                string srcHandle = string.IsNullOrWhiteSpace(xMeta.SourceHandle) ? pl.Handle.ToString() : xMeta.SourceHandle;
                if (!seenHandles.Add(srcHandle)) continue;

                if (TryReadPlanCenterline(pl, out PlanPipeCenterline? cl, out double len) && cl != null && len >= 0.1)
                {
                    mains.Add(new PlanPipeExistingMain(
                        pl.Handle.ToString(),
                        srcHandle,
                        cl.Points,
                        cl.Bulges,
                        cl.IsClosed,
                        xMeta.DiameterMm,
                        xMeta.Service,
                        xMeta.PipeMaterial,
                        EffectiveWidthDrawingUnits: 0.0));
                }
            }
            tr.Commit();
            return mains;
        }
        catch
        {
            return Array.Empty<PlanPipeExistingMain>();
        }
    }

    public static ProfileSheetData? TryExtractLongestProfile(ZwApp.Document doc, out string sourceSummary)
    {
        sourceSummary = string.Empty;
        if (doc?.Database == null) return null;

        try
        {
            var xFilter = new ZwEd.SelectionFilter(new[]
            {
                new ZwDb.TypedValue((int)ZwDb.DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName)
            });
            IReadOnlyList<ZwDb.ObjectId> xdataIds = SelectObjectIdsByNativeFilter(doc, xFilter);

            ZwDb.ObjectId[] impliedIds = Array.Empty<ZwDb.ObjectId>();
            try
            {
                ZwEd.PromptSelectionResult implied = doc.Editor.SelectImplied();
                if (implied.Status == ZwEd.PromptStatus.OK && implied.Value != null)
                    impliedIds = implied.Value.GetObjectIds();
            }
            catch
            {
                impliedIds = Array.Empty<ZwDb.ObjectId>();
            }

            List<(double X, double Y, double Z)>? chosenPts = null;
            double chosenLen = 0.0;
            PlanPipeXDataMeta? chosenMeta = null;
            bool fromPickFirst = false;

            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var xMetaBySource = new Dictionary<string, PlanPipeXDataMeta>(StringComparer.OrdinalIgnoreCase);
                List<(double X, double Y, double Z)>? bestLinkedPts = null;
                double bestLinkedLen = 0.0;
                PlanPipeXDataMeta? bestLinkedMeta = null;

                foreach (ZwDb.ObjectId id in xdataIds)
                {
                    if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent || ent.IsErased)
                        continue;
                    if (!TryReadPlanPipeXData(ent, out PlanPipeXDataMeta? xMeta, out string role) || xMeta == null)
                        continue;

                    if (!string.IsNullOrWhiteSpace(xMeta.SourceHandle) && !xMetaBySource.ContainsKey(xMeta.SourceHandle))
                        xMetaBySource[xMeta.SourceHandle] = xMeta;

                    if (ent is ZwDb.Polyline pl && pl.NumberOfVertices >= 2
                        && string.Equals(role, PlanPipeMetadata.RoleCenter, StringComparison.OrdinalIgnoreCase))
                    {
                        var pts = ReadPolylinePoints(pl);
                        double len = Compute2DLength(pts);
                        if (len >= 0.5 && len > bestLinkedLen)
                        {
                            bestLinkedLen = len;
                            bestLinkedPts = pts;
                            bestLinkedMeta = xMeta;
                        }
                    }
                }

                if (impliedIds.Length > 0)
                {
                    List<(double X, double Y, double Z)>? pfPts = null;
                    double pfLen = 0.0;
                    PlanPipeXDataMeta? pfMeta = null;
                    int checkedPf = 0;
                    foreach (ZwDb.ObjectId id in impliedIds)
                    {
                        if (++checkedPf > 500) break;
                        if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent || ent.IsErased)
                            continue;

                        List<(double X, double Y, double Z)>? pts = null;
                        if (ent is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
                            pts = ReadPolylinePoints(pl);
                        else if (ent is ZwDb.Line ln)
                            pts = new List<(double X, double Y, double Z)>(2)
                            {
                                (ln.StartPoint.X, ln.StartPoint.Y, ln.StartPoint.Z),
                                (ln.EndPoint.X, ln.EndPoint.Y, ln.EndPoint.Z),
                            };
                        if (pts == null) continue;

                        double len = Compute2DLength(pts);
                        if (len < 0.5 || len <= pfLen) continue;

                        PlanPipeXDataMeta? meta = null;
                        if (!TryReadPlanPipeXData(ent, out meta, out _) || meta == null)
                            xMetaBySource.TryGetValue(ent.Handle.ToString(), out meta);

                        pfLen = len;
                        pfPts = pts;
                        pfMeta = meta;
                    }

                    if (pfPts != null)
                    {
                        chosenPts = pfPts;
                        chosenLen = pfLen;
                        chosenMeta = pfMeta;
                        fromPickFirst = true;
                    }
                }

                if (chosenPts == null && bestLinkedPts != null)
                {
                    chosenPts = bestLinkedPts;
                    chosenLen = bestLinkedLen;
                    chosenMeta = bestLinkedMeta;
                }

                if (chosenPts == null)
                {
                    var ms = (ZwDb.BlockTableRecord)tr.GetObject(
                        ZwDb.SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), ZwDb.OpenMode.ForRead);
                    if (IsSmallDrawing(ms, MaxScanEntities))
                    {
                        List<(double X, double Y, double Z)>? bestPts = null;
                        double bestLen = 0.0;
                        foreach (ZwDb.ObjectId id in ms)
                        {
                            if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Polyline pl || pl.NumberOfVertices < 2)
                                continue;
                            string layer = pl.Layer ?? string.Empty;
                            if (layer.StartsWith("PPIEP_PIPE_", StringComparison.OrdinalIgnoreCase))
                                continue;
                            var pts = ReadPolylinePoints(pl);
                            double len = Compute2DLength(pts);
                            if (len >= 0.5 && len > bestLen)
                            {
                                bestLen = len;
                                bestPts = pts;
                            }
                        }
                        if (bestPts != null)
                        {
                            chosenPts = bestPts;
                            chosenLen = bestLen;
                        }
                    }
                }

                tr.Commit();
            }

            if (chosenPts == null) return null;

            ProfileSheetData? sheet = RecentSourceStore.BuildProfileFromPolylineVertices(
                fromPickFirst ? "선 선택 도면 노선" : "도면 실객체 추출",
                chosenPts,
                defaultDiameterMm: chosenMeta?.DiameterMm ?? 500.0,
                linkedPipeService: chosenMeta?.Service,
                linkedDiameterMm: chosenMeta?.DiameterMm,
                linkedPipeMaterial: chosenMeta?.PipeMaterial,
                linkedSourceHandle: chosenMeta?.SourceHandle);
            if (sheet == null) return null;

            string elevTag = sheet.IsAssumedElevation ? " · 2D 임시표고" : string.Empty;
            string xdataTag = chosenMeta != null
                ? $" · XData 연동 ({PlanPipeDrawEngine.GetStyle(chosenMeta.Service).KoreanName} {chosenMeta.PipeMaterial} D{chosenMeta.DiameterMm})"
                : string.Empty;
            string prefix = fromPickFirst ? "[선 선택 추출]" : "[도면 자동 추출]";
            sourceSummary = $"{prefix} 폴리선 {sheet.Stations.Count}측점 (연장 {chosenLen:0.#}m){elevTag}{xdataTag}";
            return sheet;
        }
        catch
        {
            sourceSummary = string.Empty;
            return null;
        }
    }

    public static ProfileSheetData? PickProfilePolyline(ZwApp.Document doc, ZwEd.Editor ed, out string sourceSummary)
    {
        sourceSummary = string.Empty;
        if (doc?.Database == null || ed == null) return null;

        var opt = new ZwEd.PromptEntityOptions("\n[도면 선택] 종/횡단 기준 노선 Polyline 또는 Line을 선택하세요: ");
        var res = ed.GetEntity(opt);
        if (res.Status != ZwEd.PromptStatus.OK || res.ObjectId.IsNull) return null;

        try
        {
            List<(double X, double Y, double Z)>? pts = null;
            PlanPipeXDataMeta? linkedMeta = null;
            string pickedHandle = string.Empty;

            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                ZwDb.DBObject obj = tr.GetObject(res.ObjectId, ZwDb.OpenMode.ForRead);
                if (obj is ZwDb.Entity ent)
                {
                    pickedHandle = ent.Handle.ToString();
                    TryReadPlanPipeXData(ent, out linkedMeta, out _);
                }
                if (obj is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
                {
                    pts = ReadPolylinePoints(pl);
                }
                else if (obj is ZwDb.Line ln)
                {
                    pts = new List<(double X, double Y, double Z)>(2)
                    {
                        (ln.StartPoint.X, ln.StartPoint.Y, ln.StartPoint.Z),
                        (ln.EndPoint.X, ln.EndPoint.Y, ln.EndPoint.Z),
                    };
                }
                tr.Commit();
            }

            if (pts != null && linkedMeta == null && !string.IsNullOrEmpty(pickedHandle))
            {
                var xFilter = new ZwEd.SelectionFilter(new[]
                {
                    new ZwDb.TypedValue((int)ZwDb.DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName)
                });
                IReadOnlyList<ZwDb.ObjectId> xdataIds = SelectObjectIdsByNativeFilter(doc, xFilter);
                if (xdataIds.Count > 0)
                {
                    using var tr2 = doc.Database.TransactionManager.StartTransaction();
                    foreach (ZwDb.ObjectId id in xdataIds)
                    {
                        if (tr2.GetObject(id, ZwDb.OpenMode.ForRead) is ZwDb.Entity other
                            && !other.IsErased
                            && TryReadPlanPipeXData(other, out PlanPipeXDataMeta? candidateMeta, out _)
                            && candidateMeta != null
                            && string.Equals(candidateMeta.SourceHandle, pickedHandle, StringComparison.OrdinalIgnoreCase))
                        {
                            linkedMeta = candidateMeta;
                            break;
                        }
                    }
                    tr2.Commit();
                }
            }

            if (pts == null) return null;
            double totalLen = Compute2DLength(pts);
            string? resolvedSourceHandle = linkedMeta != null
                ? (string.IsNullOrWhiteSpace(linkedMeta.SourceHandle) ? pickedHandle : linkedMeta.SourceHandle)
                : null;
            ProfileSheetData? sheet = RecentSourceStore.BuildProfileFromPolylineVertices(
                "도면 선택 노선",
                pts,
                defaultDiameterMm: linkedMeta?.DiameterMm ?? 500.0,
                linkedPipeService: linkedMeta?.Service,
                linkedDiameterMm: linkedMeta?.DiameterMm,
                linkedPipeMaterial: linkedMeta?.PipeMaterial,
                linkedSourceHandle: resolvedSourceHandle);
            if (sheet == null) return null;

            string elevTag = sheet.IsAssumedElevation ? " · 2D 임시표고" : string.Empty;
            string xdataTag = linkedMeta != null
                ? $" · XData 연동 ({PlanPipeDrawEngine.GetStyle(linkedMeta.Service).KoreanName} {linkedMeta.PipeMaterial} D{linkedMeta.DiameterMm})"
                : string.Empty;
            sourceSummary = $"[도면 선택 노선] {sheet.Stations.Count}측점 (연장 {totalLen:0.#}m){elevTag}{xdataTag}";
            return sheet;
        }
        catch
        {
            sourceSummary = string.Empty;
            return null;
        }
    }

        public static bool TryPickPlacementPoint(ZwEd.Editor? ed, string featureName, out double x, out double y)
    {
        x = 0.0;
        y = 0.0;
        if (ed == null) return true;

        var opt = new ZwEd.PromptPointOptions(
            $"\n[{featureName}] 도면을 배치할 좌측 하단 위치를 클릭하세요 (Enter=원점 0,0 / Esc=취소): ")
        {
            AllowNone = true
        };
        ZwEd.PromptPointResult res = ed.GetPoint(opt);
        if (res.Status == ZwEd.PromptStatus.OK)
        {
            x = res.Value.X;
            y = res.Value.Y;
            return true;
        }
        if (res.Status == ZwEd.PromptStatus.None)
        {
            x = 0.0;
            y = 0.0;
            return true;
        }
        return false;
    }

    public static IReadOnlyList<PlanPipeCenterline> TryReadPickFirstPlanCenterlines(
        ZwApp.Document doc,
        ZwEd.Editor ed,
        out string summary)
    {
        summary = string.Empty;
        if (doc?.Database == null || ed == null) return Array.Empty<PlanPipeCenterline>();

        try
        {
            ZwEd.PromptSelectionResult sel = ed.SelectImplied();
            if (sel.Status != ZwEd.PromptStatus.OK || sel.Value == null || sel.Value.Count == 0)
                return Array.Empty<PlanPipeCenterline>();

            var list = new List<PlanPipeCenterline>();
            double totalLen = 0.0;
            int inspected = 0;

            using var tr = doc.Database.TransactionManager.StartTransaction();
            foreach (ZwDb.ObjectId id in sel.Value.GetObjectIds())
            {
                if (++inspected > 500) break;
                if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent || ent.IsErased) continue;
                string layer = ent.Layer ?? string.Empty;
                if (layer.StartsWith("PPIEP_PIPE_", StringComparison.OrdinalIgnoreCase)
                    || layer.StartsWith("PPIEP_PROFILE_", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (TryReadPlanCenterline(ent, out PlanPipeCenterline? cl, out double len) && cl != null && len >= 0.1)
                {
                    list.Add(cl);
                    totalLen += len;
                }
            }
            tr.Commit();

            if (list.Count > 0)
                summary = $"[선 선택 자동 인식] {list.Count}노선 (총 연장 {totalLen:0.#}m)";
            return list;
        }
        catch
        {
            summary = string.Empty;
            return Array.Empty<PlanPipeCenterline>();
        }
    }

    public static IReadOnlyList<PlanPipeCenterline> TryExtractPlanCenterlines(ZwApp.Document doc, out string summary)
    {
        summary = string.Empty;
        if (doc?.Database == null) return Array.Empty<PlanPipeCenterline>();

        try
        {
            var list = new List<PlanPipeCenterline>();
            double totalLen = 0.0;

            using var tr = doc.Database.TransactionManager.StartTransaction();
            var ms = (ZwDb.BlockTableRecord)tr.GetObject(
                ZwDb.SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), ZwDb.OpenMode.ForRead);

            int scanned = 0;
            foreach (ZwDb.ObjectId id in ms)
            {
                if (++scanned > MaxScanEntities || list.Count >= 20) break;
                if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent) continue;
                string layer = ent.Layer ?? string.Empty;
                if (layer.StartsWith("PPIEP_PIPE_", StringComparison.OrdinalIgnoreCase)
                    || layer.StartsWith("PPIEP_PROFILE_", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (TryReadPlanCenterline(ent, out PlanPipeCenterline? cl, out double len) && cl != null && len >= 0.5)
                {
                    list.Add(cl);
                    totalLen += len;
                }
            }
            tr.Commit();

            if (list.Count == 0) return Array.Empty<PlanPipeCenterline>();
            summary = $"[도면 자동 인식] {list.Count}노선 (총 연장 {totalLen:0.#}m)";
            return list;
        }
        catch
        {
            summary = string.Empty;
            return Array.Empty<PlanPipeCenterline>();
        }
    }

    public static IReadOnlyList<PlanPipeCenterline> PickPlanCenterlines(ZwApp.Document doc, ZwEd.Editor ed, out string summary)
    {
        summary = string.Empty;
        if (doc?.Database == null || ed == null) return Array.Empty<PlanPipeCenterline>();

        var pso = new ZwEd.PromptSelectionOptions
        {
            MessageForAdding = "\n[평면관로] 이중선 관로로 변환할 선(Line/Polyline/Arc)을 선택하세요: "
        };
        var filter = new ZwEd.SelectionFilter(new[]
        {
            new ZwDb.TypedValue((int)ZwDb.DxfCode.Start, "LINE,LWPOLYLINE,ARC")
        });
        var sel = ed.GetSelection(pso, filter);
        if (sel.Status != ZwEd.PromptStatus.OK || sel.Value == null || sel.Value.Count == 0)
            return Array.Empty<PlanPipeCenterline>();

        try
        {
            var list = new List<PlanPipeCenterline>();
            double totalLen = 0.0;
            using var tr = doc.Database.TransactionManager.StartTransaction();
            foreach (ZwDb.ObjectId id in sel.Value.GetObjectIds())
            {
                if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is ZwDb.Entity ent
                    && TryReadPlanCenterline(ent, out PlanPipeCenterline? cl, out double len)
                    && cl != null && len >= 0.1)
                {
                    list.Add(cl);
                    totalLen += len;
                }
            }
            tr.Commit();

            if (list.Count > 0)
                summary = $"[도면 선택 완료] {list.Count}노선 (총 연장 {totalLen:0.#}m)";
            return list;
        }
        catch
        {
            summary = string.Empty;
            return Array.Empty<PlanPipeCenterline>();
        }
    }

    private static bool TryReadPlanCenterline(ZwDb.Entity ent, out PlanPipeCenterline? centerline, out double length)
    {
        centerline = null;
        length = 0.0;

        if (ent is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
        {
            int count = Math.Min(pl.NumberOfVertices, RecentSourceStore.MaxExtractedStations + 1);
            var pts = new List<(double X, double Y)>(count);
            var bulges = new List<double>(count);
            double bulgeSign = pl.Normal.Z < 0 ? -1.0 : 1.0;
            for (int i = 0; i < count; i++)
            {
                ZwGe.Point3d p = pl.GetPoint3dAt(i);
                pts.Add((p.X, p.Y));
                bulges.Add(pl.GetBulgeAt(i) * bulgeSign);
            }
            int segCount = pl.Closed ? pts.Count : pts.Count - 1;
            double total = 0.0;
            for (int i = 0; i < segCount; i++)
            {
                total += PlanPipeDrawEngine.ComputeSegmentLength(
                    pts[i], pts[(i + 1) % pts.Count], bulges[i]);
            }
            length = total;
            centerline = new PlanPipeCenterline(pl.Handle.ToString(), pts, pl.Closed, bulges);
            return true;
        }
        if (ent is ZwDb.Arc arc)
        {
            double totalAngle = arc.TotalAngle;
            if (totalAngle <= 1e-6 || totalAngle >= 2.0 * Math.PI - 1e-6)
                return false;
            double bulge = Math.Tan(totalAngle * 0.25) * (arc.Normal.Z < 0 ? -1.0 : 1.0);
            length = arc.Radius * totalAngle;
            centerline = new PlanPipeCenterline(
                arc.Handle.ToString(),
                new (double X, double Y)[]
                {
                    (arc.StartPoint.X, arc.StartPoint.Y),
                    (arc.EndPoint.X, arc.EndPoint.Y)
                },
                IsClosed: false,
                Bulges: new[] { bulge, 0.0 });
            return true;
        }
        if (ent is ZwDb.Line ln)
        {
            var a = ln.StartPoint;
            var b = ln.EndPoint;
            length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            centerline = new PlanPipeCenterline(
                ln.Handle.ToString(),
                new (double X, double Y)[] { (a.X, a.Y), (b.X, b.Y) },
                IsClosed: false);
            return true;
        }
        return false;
    }

    public static LsoRequest? TryAutoExtractLongitudinalObstacles(ZwApp.Document doc, string routeId, out string sourceSummary)
    {
        sourceSummary = string.Empty;
        if (doc?.Database == null) return null;

        try
        {
            using var tr = doc.Database.TransactionManager.StartTransaction();
            var ms = (ZwDb.BlockTableRecord)tr.GetObject(
                ZwDb.SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), ZwDb.OpenMode.ForRead);

            ZwDb.ObjectId bestId = ZwDb.ObjectId.Null;
            List<(double X, double Y, double Z)>? bestPts = null;
            double bestLen = 0.0;
            var candidateIds = new List<ZwDb.ObjectId>();

            int scanned = 0;
            foreach (ZwDb.ObjectId id in ms)
            {
                if (++scanned > MaxScanEntities) break;
                ZwDb.DBObject obj = tr.GetObject(id, ZwDb.OpenMode.ForRead);
                if (obj is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
                {
                    var pts = ReadPolylinePoints(pl);
                    double len = Compute2DLength(pts);
                    if (len >= 0.5 && len > bestLen)
                    {
                        bestLen = len;
                        bestId = id;
                        bestPts = pts;
                    }
                    candidateIds.Add(id);
                }
                else if (obj is ZwDb.Line || obj is ZwDb.Circle)
                {
                    candidateIds.Add(id);
                }
            }

            if (bestId.IsNull || bestPts == null || bestPts.Count < 2)
            {
                tr.Commit();
                return null;
            }

            var segments = new List<LsoSegment>(bestPts.Count - 1);
            for (int i = 0; i + 1 < bestPts.Count; i++)
            {
                segments.Add(new LsoSegment(
                    $"SEG{i + 1}",
                    new LsoPoint2(bestPts[i].X, bestPts[i].Y),
                    new LsoPoint2(bestPts[i + 1].X, bestPts[i + 1].Y)));
            }

            var obstacles = new List<LsoObstacle>();
            int idx = 1;
            foreach (ZwDb.ObjectId id in candidateIds)
            {
                if (id == bestId) continue;
                if (obstacles.Count >= MaxExtractedObstacles) break;
                if (ReadLsoObstacle(tr, id, $"OB-{idx:00}") is LsoObstacle ob)
                {
                    obstacles.Add(ob);
                    idx++;
                }
            }
            tr.Commit();

            sourceSummary = $"[도면 자동 추출] 노선 {segments.Count}구간 · 지장물 {obstacles.Count}건";
            return new LsoRequest(
                LsoMode.QUERY, routeId, "r1", "r1", segments, true,
                "FLT_ALL", true, obstacles, 1e-9,
                new List<LsoAttrInput>(), false, false);
        }
        catch
        {
            sourceSummary = string.Empty;
            return null;
        }
    }

    public static XsoRequest? TryAutoExtractCrossSectionObstacles(
        ZwApp.Document doc,
        string stationOcc,
        double halfLen,
        out string sourceSummary)
    {
        sourceSummary = string.Empty;
        if (doc?.Database == null) return null;

        try
        {
            using var tr = doc.Database.TransactionManager.StartTransaction();
            var ms = (ZwDb.BlockTableRecord)tr.GetObject(
                ZwDb.SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), ZwDb.OpenMode.ForRead);

            ZwDb.ObjectId bestId = ZwDb.ObjectId.Null;
            List<(double X, double Y, double Z)>? bestPts = null;
            double bestLen = 0.0;
            var candidateIds = new List<ZwDb.ObjectId>();

            int scanned = 0;
            foreach (ZwDb.ObjectId id in ms)
            {
                if (++scanned > MaxScanEntities) break;
                ZwDb.DBObject obj = tr.GetObject(id, ZwDb.OpenMode.ForRead);
                if (obj is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
                {
                    var pts = ReadPolylinePoints(pl);
                    double len = Compute2DLength(pts);
                    if (len >= 0.5 && len > bestLen)
                    {
                        bestLen = len;
                        bestId = id;
                        bestPts = pts;
                    }
                    candidateIds.Add(id);
                }
                else if (obj is ZwDb.Line ln)
                {
                    var pts = new List<(double X, double Y, double Z)>(2)
                    {
                        (ln.StartPoint.X, ln.StartPoint.Y, ln.StartPoint.Z),
                        (ln.EndPoint.X, ln.EndPoint.Y, ln.EndPoint.Z),
                    };
                    double len = Compute2DLength(pts);
                    if (len >= 0.5 && len > bestLen)
                    {
                        bestLen = len;
                        bestId = id;
                        bestPts = pts;
                    }
                    candidateIds.Add(id);
                }
                else if (obj is ZwDb.Circle)
                {
                    candidateIds.Add(id);
                }
            }

            if (bestId.IsNull || bestPts == null || bestPts.Count < 2)
            {
                tr.Commit();
                return null;
            }

            (double ox, double oy, double nx, double ny) = ComputeMidpointPerpendicular(bestPts);

            var obstacles = new List<XsoObstacle>();
            int idx = 1;
            foreach (ZwDb.ObjectId id in candidateIds)
            {
                if (id == bestId) continue;
                if (obstacles.Count >= MaxExtractedObstacles) break;
                if (ReadXsoObstacle(tr, id, $"XOB-{idx:00}") is XsoObstacle ob)
                {
                    obstacles.Add(ob);
                    idx++;
                }
            }
            tr.Commit();

            sourceSummary = $"[도면 자동 추출] 단면 기준선 · 지장물 {obstacles.Count}건";
            return new XsoRequest(
                XsoMode.QUERY, stationOcc, "r1", "r1",
                new XsoFrame(ox, oy, nx, ny, halfLen),
                halfLen > 0, "FLT_ALL", true, obstacles, 1e-9,
                new List<XsoAttrInput>(), false, false);
        }
        catch
        {
            sourceSummary = string.Empty;
            return null;
        }
    }

    public static IReadOnlyList<EtRow>? TryExtractEarthworkFromDrawing(ZwApp.Document doc, out string sourceSummary)
    {
        sourceSummary = string.Empty;
        if (doc?.Database == null) return null;

        try
        {
            List<(double X, double Y, double Z)>? bestPts = null;
            double bestLen = 0.0;
            List<(double X, double Y, double Z)>? bestCenterlinePts = null;
            double bestCenterlineLen = 0.0;
            int centerlineDiameterMm = 300;
            PlanPipeService? centerlineService = null;

            using var tr = doc.Database.TransactionManager.StartTransaction();
            var ms = (ZwDb.BlockTableRecord)tr.GetObject(
                ZwDb.SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), ZwDb.OpenMode.ForRead);

            int scanned = 0;
            foreach (ZwDb.ObjectId id in ms)
            {
                if (++scanned > MaxScanEntities) break;
                if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Polyline pl || pl.NumberOfVertices < 2)
                    continue;

                bool isCenterline = TryReadPlanPipeXData(pl, out PlanPipeXDataMeta? xMeta, out string role)
                    && xMeta != null
                    && string.Equals(role, PlanPipeMetadata.RoleCenter, StringComparison.OrdinalIgnoreCase);
                if (!isCenterline && IsExcludedEarthworkLayer(pl.Layer))
                    continue;

                var pts = ReadPolylinePoints(pl);
                double len = Compute2DLength(pts);
                if (len < 0.5)
                    continue;

                if (isCenterline)
                {
                    if (len > bestCenterlineLen)
                    {
                        bestCenterlineLen = len;
                        bestCenterlinePts = pts;
                        centerlineDiameterMm = xMeta!.DiameterMm;
                        centerlineService = xMeta.Service;
                    }
                }
                else if (len > bestLen)
                {
                    bestLen = len;
                    bestPts = pts;
                }
            }
            tr.Commit();

            bool usedCenterline = bestCenterlinePts != null;
            if (usedCenterline) bestPts = bestCenterlinePts;
            if (bestPts == null || bestPts.Count < 2) return null;

            var segLens = new List<double>(bestPts.Count - 1);
            for (int i = 0; i + 1 < bestPts.Count; i++)
            {
                double dx = bestPts[i + 1].X - bestPts[i].X;
                double dy = bestPts[i + 1].Y - bestPts[i].Y;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d >= 1e-6) segLens.Add(d);
            }

            double trenchAreaPerM = RecentSourceStore.ResolveStandardTrenchAreaPerM(
                usedCenterline ? centerlineDiameterMm : 300);
            IReadOnlyList<EtRow> rows = RecentSourceStore.BuildEarthworkRowsFromPolylineLengths(segLens, trenchAreaPerM);
            if (rows.Count == 0) return null;

            string servicePrefix = usedCenterline && centerlineService is PlanPipeService service
                ? $"{PlanPipeDrawEngine.GetStyle(service).KoreanName} D{centerlineDiameterMm} · "
                : string.Empty;
            sourceSummary = $"[도면 개략 산정] 노선 {rows.Count}구간({servicePrefix}표준 굴착단면 균일 적용 · 실측 토량은 CSV 불러오기)";
            return rows;
        }
        catch
        {
            sourceSummary = string.Empty;
            return null;
        }
    }

    private static bool IsExcludedEarthworkLayer(string? layer)
    {
        if (string.IsNullOrWhiteSpace(layer)) return false;
        string name = layer!.Trim();
        return name.StartsWith("PPIEP_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("PT_", StringComparison.OrdinalIgnoreCase);
    }

    private static List<(double X, double Y, double Z)> ReadPolylinePoints(ZwDb.Polyline pl)
    {
        int count = Math.Min(pl.NumberOfVertices, RecentSourceStore.MaxExtractedStations + 1);
        var pts = new List<(double X, double Y, double Z)>(count);
        for (int i = 0; i < count; i++)
        {
            ZwGe.Point3d p = pl.GetPoint3dAt(i);
            double z = Math.Abs(p.Z) > 1e-6 ? p.Z : pl.Elevation;
            pts.Add((p.X, p.Y, z));
        }
        return pts;
    }

    private static double Compute2DLength(IReadOnlyList<(double X, double Y, double Z)> pts)
    {
        double total = 0.0;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            double dx = pts[i + 1].X - pts[i].X;
            double dy = pts[i + 1].Y - pts[i].Y;
            total += Math.Sqrt(dx * dx + dy * dy);
        }
        return total;
    }

    private static (double Ox, double Oy, double Nx, double Ny) ComputeMidpointPerpendicular(
        IReadOnlyList<(double X, double Y, double Z)> pts)
    {
        int midIdx = Math.Max(0, (pts.Count - 2) / 2);
        var a = pts[midIdx];
        var b = pts[midIdx + 1];
        double ox = 0.5 * (a.X + b.X);
        double oy = 0.5 * (a.Y + b.Y);
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-9) return (ox, oy, 0.0, 1.0);
        return (ox, oy, -dy / len, dx / len);
    }

    private static LsoObstacle? ReadLsoObstacle(ZwDb.Transaction tr, ZwDb.ObjectId id, string fallbackKey)
    {
        if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent) return null;
        string key = $"{fallbackKey}_{ent.Handle}";
        if (ent is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
        {
            var pts = new List<LsoPoint2>(pl.NumberOfVertices);
            bool hasZ = Math.Abs(pl.Elevation) > 1e-6;
            for (int i = 0; i < pl.NumberOfVertices; i++)
            {
                ZwGe.Point3d p = pl.GetPoint3dAt(i);
                if (Math.Abs(p.Z) > 1e-6) hasZ = true;
                pts.Add(new LsoPoint2(p.X, p.Y));
            }
            double? clr = hasZ ? Math.Abs(pl.Elevation) : (double?)null;
            return new LsoObstacle(key, pts, pl.Closed, hasZ, clr);
        }
        if (ent is ZwDb.Line ln)
        {
            bool hasZ = Math.Abs(ln.StartPoint.Z) > 1e-6 || Math.Abs(ln.EndPoint.Z) > 1e-6;
            double? clr = hasZ ? Math.Min(Math.Abs(ln.StartPoint.Z), Math.Abs(ln.EndPoint.Z)) : (double?)null;
            return new LsoObstacle(key,
                new[] { new LsoPoint2(ln.StartPoint.X, ln.StartPoint.Y), new LsoPoint2(ln.EndPoint.X, ln.EndPoint.Y) },
                false, hasZ, clr);
        }
        if (ent is ZwDb.Circle cir)
        {
            var pts = new List<LsoPoint2>(8);
            double r = Math.Max(cir.Radius, 0.05);
            for (int k = 0; k < 8; k++)
            {
                double ang = k * Math.PI / 4.0;
                pts.Add(new LsoPoint2(cir.Center.X + r * Math.Cos(ang), cir.Center.Y + r * Math.Sin(ang)));
            }
            bool hasZ = Math.Abs(cir.Center.Z) > 1e-6;
            double? clr = hasZ ? Math.Abs(cir.Center.Z) : (double?)null;
            return new LsoObstacle(key, pts, true, hasZ, clr);
        }
        return null;
    }

    private static XsoObstacle? ReadXsoObstacle(ZwDb.Transaction tr, ZwDb.ObjectId id, string fallbackKey)
    {
        if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent) return null;
        string key = $"{fallbackKey}_{ent.Handle}";
        if (ent is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
        {
            var pts = new List<XsoPoint2>(pl.NumberOfVertices);
            double? z = Math.Abs(pl.Elevation) > 1e-6 ? pl.Elevation : (double?)null;
            for (int i = 0; i < pl.NumberOfVertices; i++)
            {
                ZwGe.Point3d p = pl.GetPoint3dAt(i);
                if (!z.HasValue && Math.Abs(p.Z) > 1e-6) z = p.Z;
                pts.Add(new XsoPoint2(p.X, p.Y));
            }
            return new XsoObstacle(key, "POLYLINE", pts, pl.Closed, z.HasValue, z, z.HasValue ? Math.Abs(z.Value) : (double?)null);
        }
        if (ent is ZwDb.Line ln)
        {
            bool hasZ = Math.Abs(ln.StartPoint.Z) > 1e-6 || Math.Abs(ln.EndPoint.Z) > 1e-6;
            double? z = hasZ ? 0.5 * (ln.StartPoint.Z + ln.EndPoint.Z) : (double?)null;
            return new XsoObstacle(key, "LINE",
                new[] { new XsoPoint2(ln.StartPoint.X, ln.StartPoint.Y), new XsoPoint2(ln.EndPoint.X, ln.EndPoint.Y) },
                false, hasZ, z, z.HasValue ? Math.Abs(z.Value) : (double?)null);
        }
        if (ent is ZwDb.Circle cir)
        {
            var pts = new List<XsoPoint2>(8);
            double r = Math.Max(cir.Radius, 0.05);
            for (int k = 0; k < 8; k++)
            {
                double ang = k * Math.PI / 4.0;
                pts.Add(new XsoPoint2(cir.Center.X + r * Math.Cos(ang), cir.Center.Y + r * Math.Sin(ang)));
            }
            bool hasZ = Math.Abs(cir.Center.Z) > 1e-6;
            double? z = hasZ ? cir.Center.Z : (double?)null;
            return new XsoObstacle(key, "CIRCLE", pts, true, hasZ, z, z.HasValue ? Math.Abs(z.Value) : (double?)null);
        }
        return null;
    }

    private static bool IsExcludedHydraulicLayer(string? layer)
    {
        if (string.IsNullOrWhiteSpace(layer)) return false;
        string l = layer!;
        return l.StartsWith("PPIEP_SWMM_", StringComparison.OrdinalIgnoreCase)
            || l.StartsWith("PPIEP_PROFILE_", StringComparison.OrdinalIgnoreCase)
            || string.Equals(l, PlanPipeMetadata.QuantityTableLayerName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(l, PlanPipeDrawEngine.LabelLayerName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(l, PlanPipeDrawEngine.ManholeLayerName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPlanPipeWallLayer(string? layer)
    {
        if (string.IsNullOrWhiteSpace(layer)) return false;
        string l = layer!;
        return l.StartsWith("PPIEP_PIPE_", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(l, PlanPipeDrawEngine.CenterlineLayerName, StringComparison.OrdinalIgnoreCase);
    }

        public static (IReadOnlyList<CadHydraulicPolyline> Lines, IReadOnlyList<CadHydraulicNodePoint> Points, string SourceSummary)
        ExtractHydraulicNetworkAuto(ZwApp.Document doc)
    {
        if (doc?.Database == null)
            return (Array.Empty<CadHydraulicPolyline>(), Array.Empty<CadHydraulicNodePoint>(), string.Empty);

        try
        {
            var xdataLines = new List<CadHydraulicPolyline>();
            var generalLines = new List<CadHydraulicPolyline>();
            var points = new List<CadHydraulicNodePoint>();
            bool largeDrawingSkipped = false;

            using (doc.LockDocument())
            {
                var xFilter = new ZwEd.SelectionFilter(new[]
                {
                    new ZwDb.TypedValue((int)ZwDb.DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName)
                });
                IReadOnlyList<ZwDb.ObjectId> xdataIds = SelectObjectIdsByNativeFilter(doc, xFilter);

                using var tr = doc.Database.TransactionManager.StartTransaction();
                foreach (ZwDb.ObjectId id in xdataIds)
                {
                    if (xdataLines.Count >= 500) break;
                    if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Polyline pl || pl.IsErased || pl.NumberOfVertices < 2)
                        continue;
                    if (TryReadPlanPipeXData(pl, out PlanPipeXDataMeta? xMeta, out string role)
                        && xMeta != null
                        && string.Equals(role, PlanPipeMetadata.RoleCenter, StringComparison.OrdinalIgnoreCase))
                    {
                        var pts = ReadPolylinePoints(pl);
                        xdataLines.Add(new CadHydraulicPolyline(
                            pl.Handle.ToString(), pts, xMeta.DiameterMm, pl.Layer ?? string.Empty, xMeta.Service, xMeta.PipeMaterial));
                    }
                }

                if (xdataLines.Count == 0)
                {
                    var ms = (ZwDb.BlockTableRecord)tr.GetObject(
                        ZwDb.SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), ZwDb.OpenMode.ForRead);
                    if (!IsSmallDrawing(ms, MaxScanEntities))
                    {
                        largeDrawingSkipped = true;
                    }
                    else
                    {
                        foreach (ZwDb.ObjectId id in ms)
                        {
                            if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent) continue;
                            string layer = ent.Layer ?? string.Empty;
                            if (IsExcludedHydraulicLayer(layer)) continue;

                            if (ent is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
                            {
                                if (IsPlanPipeWallLayer(layer)) continue;
                                if (generalLines.Count < 500)
                                {
                                    var pts = ReadPolylinePoints(pl);
                                    generalLines.Add(new CadHydraulicPolyline(pl.Handle.ToString(), pts, null, layer, null, null));
                                }
                            }
                            else if (ent is ZwDb.Line ln)
                            {
                                if (IsPlanPipeWallLayer(layer)) continue;
                                if (generalLines.Count < 500)
                                {
                                    var pts = new (double X, double Y, double Z)[]
                                    {
                                        (ln.StartPoint.X, ln.StartPoint.Y, ln.StartPoint.Z),
                                        (ln.EndPoint.X, ln.EndPoint.Y, ln.EndPoint.Z),
                                    };
                                    generalLines.Add(new CadHydraulicPolyline(ln.Handle.ToString(), pts, null, layer, null, null));
                                }
                            }
                            else if (ent is ZwDb.DBPoint pt && points.Count < 500)
                            {
                                points.Add(new CadHydraulicNodePoint(pt.Handle.ToString(), pt.Position.X, pt.Position.Y, pt.Position.Z));
                            }
                        }
                    }
                }

                tr.Commit();
            }

            if (xdataLines.Count > 0)
                return (xdataLines, points, $"[평면관로 XData 자동 인식] 관로 {xdataLines.Count}노선");
            if (largeDrawingSkipped)
                return (Array.Empty<CadHydraulicPolyline>(), Array.Empty<CadHydraulicNodePoint>(), "대용량 도면 감지 — [도면 선택…]으로 해석할 관망을 지정하세요");
            if (generalLines.Count > 0)
                return (generalLines, points, $"[도면 자동 인식] 관로 {generalLines.Count}선 · 점 {points.Count}개");
            return (Array.Empty<CadHydraulicPolyline>(), Array.Empty<CadHydraulicNodePoint>(), string.Empty);
        }
        catch
        {
            return (Array.Empty<CadHydraulicPolyline>(), Array.Empty<CadHydraulicNodePoint>(), string.Empty);
        }
    }

        public static (IReadOnlyList<CadHydraulicPolyline> Lines, IReadOnlyList<CadHydraulicNodePoint> Points, string SourceSummary)
        PickHydraulicNetwork(ZwApp.Document doc, ZwEd.Editor ed)
    {
        if (doc?.Database == null || ed == null)
            return (Array.Empty<CadHydraulicPolyline>(), Array.Empty<CadHydraulicNodePoint>(), string.Empty);

        var pso = new ZwEd.PromptSelectionOptions
        {
            MessageForAdding = "\n[수리해석] 해석할 관망 객체(폴리선·선·점)를 선택하세요: "
        };
        var filter = new ZwEd.SelectionFilter(new[]
        {
            new ZwDb.TypedValue((int)ZwDb.DxfCode.Start, "LWPOLYLINE,LINE,POINT")
        });
        var sel = ed.GetSelection(pso, filter);
        if (sel.Status != ZwEd.PromptStatus.OK || sel.Value == null || sel.Value.Count == 0)
            return (Array.Empty<CadHydraulicPolyline>(), Array.Empty<CadHydraulicNodePoint>(), string.Empty);

        try
        {
            var lines = new List<CadHydraulicPolyline>();
            var points = new List<CadHydraulicNodePoint>();
            int xdataCount = 0;

            using (doc.LockDocument())
            {
                var xFilter = new ZwEd.SelectionFilter(new[]
                {
                    new ZwDb.TypedValue((int)ZwDb.DxfCode.ExtendedDataRegAppName, PlanPipeMetadata.XDataAppName)
                });
                IReadOnlyList<ZwDb.ObjectId> xdataIds = SelectObjectIdsByNativeFilter(doc, xFilter);

                using var tr = doc.Database.TransactionManager.StartTransaction();
                var metaBySource = new Dictionary<string, PlanPipeXDataMeta>(StringComparer.OrdinalIgnoreCase);
                foreach (ZwDb.ObjectId xid in xdataIds)
                {
                    if (tr.GetObject(xid, ZwDb.OpenMode.ForRead) is ZwDb.Entity xent
                        && !xent.IsErased
                        && TryReadPlanPipeXData(xent, out PlanPipeXDataMeta? xm, out _)
                        && xm != null
                        && !string.IsNullOrWhiteSpace(xm.SourceHandle)
                        && !metaBySource.ContainsKey(xm.SourceHandle))
                    {
                        metaBySource[xm.SourceHandle] = xm;
                    }
                }

                foreach (ZwDb.ObjectId id in sel.Value.GetObjectIds())
                {
                    if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent) continue;
                    string layer = ent.Layer ?? string.Empty;
                    string handle = ent.Handle.ToString();
                    PlanPipeXDataMeta? resolvedMeta = null;
                    if (!TryReadPlanPipeXData(ent, out resolvedMeta, out _) || resolvedMeta == null)
                        metaBySource.TryGetValue(handle, out resolvedMeta);

                    if (ent is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
                    {
                        var pts = ReadPolylinePoints(pl);
                        if (resolvedMeta != null) xdataCount++;
                        lines.Add(new CadHydraulicPolyline(
                            handle, pts, resolvedMeta?.DiameterMm, layer, resolvedMeta?.Service, resolvedMeta?.PipeMaterial));
                    }
                    else if (ent is ZwDb.Line ln)
                    {
                        var pts = new (double X, double Y, double Z)[]
                        {
                            (ln.StartPoint.X, ln.StartPoint.Y, ln.StartPoint.Z),
                            (ln.EndPoint.X, ln.EndPoint.Y, ln.EndPoint.Z),
                        };
                        if (resolvedMeta != null) xdataCount++;
                        lines.Add(new CadHydraulicPolyline(
                            handle, pts, resolvedMeta?.DiameterMm, layer, resolvedMeta?.Service, resolvedMeta?.PipeMaterial));
                    }
                    else if (ent is ZwDb.DBPoint pt)
                    {
                        points.Add(new CadHydraulicNodePoint(handle, pt.Position.X, pt.Position.Y, pt.Position.Z));
                    }
                }
                tr.Commit();
            }

            if (lines.Count == 0)
                return (Array.Empty<CadHydraulicPolyline>(), Array.Empty<CadHydraulicNodePoint>(), string.Empty);

            string xTag = xdataCount > 0 ? $" · XData 관경 {xdataCount}건" : "";
            return (lines, points, $"[도면 선택 완료] 관로 {lines.Count}선 · 점 {points.Count}개{xTag}");
        }
        catch
        {
            return (Array.Empty<CadHydraulicPolyline>(), Array.Empty<CadHydraulicNodePoint>(), string.Empty);
        }
    }
}
