using System;
using System.Collections.Generic;
using System.IO;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Geometry;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.ClipCopyCommand))]

namespace ppiep.Cad.ZWCAD;

public class ClipCopyCommand
{
    private const int ExtractCap = 5000;
    private static ClipCopyWindow? _activeWindow;

    private static string OptionsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ppiep", "options.json");

    [CommandMethod("PPCLIPCOPY")]
    public void ClipCopy() => CommandGuard.Run(Run, CommandDispatch.ReportError);

    private void Run()
    {
        var doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null)
        {
            System.Windows.MessageBox.Show("도면을 먼저 열거나 새로 만드세요.", "빠이프",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }
        if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
            return;

        ObjectId selectedBoundaryId = ObjectId.Null;
        ObjectId[] selectedCandidateIds = Array.Empty<ObjectId>();

        var window = new ClipCopyWindow();
        window.RequestSelectFromCad = onSelected =>
        {
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                var ed = activeDoc.Editor;
                var boundaryOpts = new PromptSelectionOptions
                {
                    SingleOnly = true,
                    MessageForAdding = "\n폐합 경계 폴리선(LWPOLYLINE)을 선택하세요",
                };
                var boundaryFilter = new SelectionFilter(new[] { new TypedValue((int)DxfCode.Start, "LWPOLYLINE") });
                var boundarySel = ed.GetSelection(boundaryOpts, boundaryFilter);
                if (boundarySel.Status != PromptStatus.OK || boundarySel.Value == null) return;
                var boundaryIds = boundarySel.Value.GetObjectIds();
                if (boundaryIds.Length != 1) return;
                var boundary = ReadBoundary(activeDoc, boundaryIds[0], out string reason);
                if (boundary == null)
                {
                    ed.WriteMessage("\n" + reason + "\n");
                    return;
                }

                ed.WriteMessage("\n복사 후보 객체를 선택하세요(내부 판정은 창에서 수행):");
                var candSel = ed.GetSelection();
                if (candSel.Status != PromptStatus.OK || candSel.Value == null) return;
                var ids = candSel.Value.GetObjectIds();
                var extracted = ExtractCandidates(activeDoc, ids);
                selectedBoundaryId = boundaryIds[0];
                selectedCandidateIds = ids;
                onSelected(boundary, extracted.Candidates, extracted.Loss);
            });
        };

        window.RequestPublish = (request, plan) =>
        {
            CadModelessBridge.Dispatch(activeDoc =>
            {
                var ed = activeDoc.Editor;
                if (selectedBoundaryId.IsNull || selectedCandidateIds.Length == 0)
                {
                    ed.WriteMessage("\n빠이프: 경계 및 후보 객체를 먼저 선택하세요.\n");
                    return;
                }
                var currentBoundary = ReadBoundary(activeDoc, selectedBoundaryId, out _);
                var current = ExtractCandidates(activeDoc, selectedCandidateIds);
                if (currentBoundary == null || !string.Equals(
                    ClipCopyEngine.ComputeRevision(currentBoundary, current.Candidates, current.Loss),
                    plan.Revision, StringComparison.Ordinal))
                {
                    const string message = "경계 또는 복사 대상이 바뀌었습니다. 클립 복사를 다시 실행하세요.";
                    ed.WriteMessage("\n" + message + "\n");
                    System.Windows.MessageBox.Show(message, "빠이프",
                        System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                    return;
                }

                switch (request.Mode)
                {
                    case ClipPublishMode.HostClipboard:
                        PublishClipboard(activeDoc, plan, current);
                        break;
                    case ClipPublishMode.DxfFile:
                        PublishFile(activeDoc, plan, request.OutputPath!, dxf: true);
                        break;
                    case ClipPublishMode.JsonSnapshot:
                        PublishFile(activeDoc, plan, request.OutputPath!, dxf: false);
                        break;
                }
            });
        };

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }


    private static ClipBoundary? ReadBoundary(Document doc, ObjectId id, out string reason)
    {
        using var tr = doc.TransactionManager.StartTransaction();
        if (id.IsErased || tr.GetObject(id, OpenMode.ForRead) is not Polyline pl || !pl.Closed)
        {
            reason = "닫힌 경계 폴리선을 선택하세요.";
            return null;
        }

        if (pl.HasBulges)
        {
            reason = "직선으로 이루어진 닫힌 경계를 선택하세요. 선택한 경계에는 원호가 있습니다.";
            return null;
        }

        var points = new List<ClipPoint>();
        for (int i = 0; i < pl.NumberOfVertices; i++)
        {
            var point = pl.GetPoint3dAt(i);
            if (!Flat(point))
            {
                reason = "XY 평면에서 Z가 0인 경계를 선택하세요.";
                return null;
            }
            points.Add(Pt(point));
        }

        reason = "";
        return new ClipBoundary(points);
    }

    private sealed class Extraction
    {
        public List<ClipCandidate> Candidates = new();
        public List<string> Loss = new();
        public Dictionary<string, ObjectId> Map = new(StringComparer.Ordinal);
    }

    private static Extraction ExtractCandidates(Document doc, ObjectId[] ids)
    {
        var result = new Extraction();
        using var tr = doc.TransactionManager.StartTransaction();
        int count = 0;
        foreach (ObjectId id in ids)
        {
            if (++count > ExtractCap)
            {
                result.Loss.Add($"후보 {ExtractCap}개 초과분 제외(한계)");
                break;
            }
            string handle = id.Handle.ToString();
            if (id.IsErased || tr.GetObject(id, OpenMode.ForRead) is not Entity entity)
            {
                result.Loss.Add(handle + ": 판독 불가(삭제됨?)");
                continue;
            }
            ClipCandidate? candidate = null;
            switch (entity)
            {
                case Line line:
                    if (Flat(line.StartPoint) && Flat(line.EndPoint))
                        candidate = new ClipCandidate(handle, ClipEntityKind.Line,
                            new[] { Pt(line.StartPoint), Pt(line.EndPoint) });
                    else result.Loss.Add(handle + ": 3D LINE(Z≠0) — XY 미지원");
                    break;
                case Polyline pl:
                    if (pl.HasBulges)
                    {
                        result.Loss.Add(handle + ": 원호가 포함된 폴리선");
                        break;
                    }
                    var pts = new List<ClipPoint>();
                    bool flat = true;
                    for (int i = 0; i < pl.NumberOfVertices; i++)
                    {
                        Point3d p = pl.GetPoint3dAt(i);
                        if (!Flat(p)) flat = false;
                        pts.Add(Pt(p));
                    }
                    if (flat) candidate = new ClipCandidate(handle, ClipEntityKind.Polyline, pts, 0, pl.Closed);
                    else result.Loss.Add(handle + ": 3D 폴리라인(Z≠0) — XY 미지원");
                    break;
                case Circle circle:
                    if (Flat(circle.Center) && Math.Abs(circle.Normal.X) <= 1e-9 && Math.Abs(circle.Normal.Y) <= 1e-9)
                        candidate = new ClipCandidate(handle, ClipEntityKind.Circle,
                            new[] { Pt(circle.Center) }, circle.Radius);
                    else result.Loss.Add(handle + ": 3D CIRCLE(Z≠0) — XY 미지원");
                    break;
                case DBPoint point:
                    if (Flat(point.Position))
                        candidate = new ClipCandidate(handle, ClipEntityKind.Point, new[] { Pt(point.Position) });
                    else result.Loss.Add(handle + ": 3D POINT(Z≠0) — XY 미지원");
                    break;
                case DBText text:
                    if (Flat(text.Position))
                        candidate = new ClipCandidate(handle, ClipEntityKind.Text, new[] { Pt(text.Position) });
                    else result.Loss.Add(handle + ": 3D TEXT(Z≠0) — XY 미지원");
                    break;
                case MText mtext:
                    if (Flat(mtext.Location))
                        candidate = new ClipCandidate(handle, ClipEntityKind.MText, new[] { Pt(mtext.Location) });
                    else result.Loss.Add(handle + ": 3D MTEXT(Z≠0) — XY 미지원");
                    break;
                default:
                    result.Loss.Add(handle + ": 미지원 종류 " + entity.GetType().Name);
                    break;
            }
            if (candidate != null)
            {
                result.Candidates.Add(candidate);
                result.Map[candidate.Id] = id;
            }
        }
        tr.Commit();
        return result;
    }

    private static bool Flat(Point3d p) => Math.Abs(p.Z) <= 1e-9;
    private static ClipPoint Pt(Point3d p) => new(p.X, p.Y);


    private static void PublishClipboard(Document doc, ClipCopyPlan plan, Extraction extraction)
    {
        string? o03 = EnsureOption("G-130", "O03");
        if (o03 == null)
        {
            doc.Editor.WriteMessage("\n빠이프: O03 선택 취소 — 클립보드 게시 도면 변경 없음\n");
            return;
        }
        var ids = new List<ObjectId>();
        foreach (var r in plan.Retained)
            if (extraction.Map.TryGetValue(r.Id, out var id)) ids.Add(id);
        if (ids.Count == 0)
        {
            doc.Editor.WriteMessage("\n빠이프: 보존 엔티티 선택 복원 불가 — 도면 변경 없음\n");
            return;
        }
        doc.Editor.SetImpliedSelection(ids.ToArray());
        string effectKey = Guid.NewGuid().ToString("N");
        doc.SendStringToExecute("COPYCLIP\n", true, false, false);

        string diagnostic = o03 switch
        {
            "RECONCILE_BY_KEY_READBACK" => "effect key " + effectKey + " 기록; 클립보드 데이터 존재=" + ClipboardPresence(),
            "MANUAL_EVIDENCE" => "effect key " + effectKey + " 기록; 사용자 확인 대기(내용 검증 불가)",
            _ => "effect key " + effectKey + " 기록; UNKNOWN 유지(내용 검증 불가)",
        };
        var receipt = new ResourceReceipt(effectKey, "clipboard", "attempt-1",
            EffectState.AppliedUnverified, false, diagnostic);
        doc.Editor.WriteMessage($"\n빠이프: 클립보드 복사 요청 {ids.Count}개 — 외부 전달 완료 ({receipt.Diagnostic})\n");
        System.Windows.MessageBox.Show(
            $"클립보드에 {ids.Count}개 객체 복사를 요청했습니다(COPYCLIP).\n" +
            "클립보드 외부 전달(붙여넣기 시 직접 확인 필요) 상태입니다.\n" +
            "대상 프로그램에서 붙여넣기로 확인하세요.\n\n" + diagnostic,
            "빠이프 — 클립 복사", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
    }

    private static string ClipboardPresence()
    {
        try { return System.Windows.Clipboard.GetDataObject() != null ? "예(존재만 확인)" : "아니오"; }
        catch (System.Exception) { return "확인 불가"; }
    }


    private static void PublishFile(Document doc, ClipCopyPlan plan, string path, bool dxf)
    {
        byte[] bytes;
        if (dxf)
        {
            string unit = DrawingUnit(doc);
            bytes = DxfWriter.WriteEntities(plan.Retained, "PT_CLIP_COPY", unit);
        }
        else
        {
            bytes = ClipCopyEngine.SerializeSnapshot(plan);
        }

        string effectKey = Guid.NewGuid().ToString("N");
        try
        {
            ClipCopyEngine.PublishNewFile(path, bytes);
            var receipt = new ResourceReceipt(effectKey, path, "attempt-1", EffectState.Verified, true, "해시 readback 일치");
            doc.Editor.WriteMessage($"\n빠이프: {(dxf ? "DXF" : "JSON")} 게시 {plan.Retained.Count}개 — 완료 ({path})\n");
            System.Windows.MessageBox.Show($"저장 완료(해시 검증): {path}\n보존 {plan.Retained.Count}개 · 제외 {plan.Excluded.Count}개",
                "빠이프 — 클립 복사", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        }
        catch (System.Exception ex)
        {
            doc.Editor.WriteMessage("\n빠이프: 클립 복사 파일을 저장하지 못했습니다. " + ex.Message + "\n");
            System.Windows.MessageBox.Show("파일을 저장하지 못했습니다. " + ex.Message,
                "빠이프 — 클립 복사", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    private static string DrawingUnit(Document doc)
    {
        var units = doc.Database.Insunits;
        return units switch
        {
            UnitsValue.Meters => "m",
            UnitsValue.Millimeters => "mm",
            UnitsValue.Centimeters => "cm",
            UnitsValue.Feet => "ft",
            UnitsValue.Inches => "in",
            _ => throw new ArgumentException("도면 INSUNITS 미지원(" + units + ") — DXF 모드 불가, JSON_SNAPSHOT 사용 가능"),
        };
    }


    private static string? EnsureOption(string featureId, string optionId)
    {
        var store = new FeatureOptionsStore(OptionsPath);
        var load = store.Load();
        if (load.State == OptionsLoadState.Corrupt)
            throw new InvalidOperationException("옵션 저장소 손상 — 게시 불가: " + load.Diagnostic);
        if (store.TryGet(featureId, optionId, out var sel) && sel != null) return sel.AlternativeKey;
        var option = OptionLedger.Find(optionId)
            ?? throw new InvalidOperationException(optionId + " 원장 항목 없음");
        var picker = new OptionChoiceWindow(option);
        WindowHost.ShowModal(picker);
        string? key = picker.SelectedKey;
        if (key == null) return null;
        store.Set(featureId, optionId, key, DateTimeOffset.UtcNow);
        store.Save();
        return key;
    }
}