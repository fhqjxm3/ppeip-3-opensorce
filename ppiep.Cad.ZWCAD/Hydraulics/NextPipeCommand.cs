using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Runtime;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.NextPipeCommand))]

namespace ppiep.Cad.ZWCAD;

public class NextPipeCommand
{
    private const string XDataApp = ConduitTags.App;
    private const int ScanCap = 10000;
    private static NextPipeWindow? _activeWindow;

    private static string OptionsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ppiep", "options.json");

    [CommandMethod("PPNEXTPIPE", CommandFlags.UsePickSet)]
    public void NextPipe() => CommandGuard.Run(Run, CommandDispatch.ReportError);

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

        var session = new HighlightSession();
        var window = new NextPipeWindow(
            ids => CadModelessBridge.Dispatch(activeDoc => ApplyHighlight(activeDoc, session, ids)),
            (path, snapshot) =>
            {
                var activeDoc = Application.DocumentManager.MdiActiveDocument;
                if (activeDoc == null) return snapshot;
                using (activeDoc.LockDocument())
                {
                    return SwmmDrawingTopology.Project(snapshot, CdeCommand.ReadNetworkEdits(activeDoc, path, snapshot.SourceSha256));
                }
            });

        var binding = TryReadBinding(doc);
        if (binding != null) window.ApplyBinding(binding.Value.LinkId, binding.Value.InpPath);

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            if (session.Applied)
                CadModelessBridge.Dispatch(activeDoc => RestoreView(activeDoc, session));
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static (string LinkId, string? InpPath)? TryReadBinding(Document doc)
    {
        try
        {
            var ed = doc.Editor;
            var sel = ed.SelectImplied();
            if (sel.Status != PromptStatus.OK || sel.Value == null) return null;
            using var tr = doc.TransactionManager.StartTransaction();
            int scanned = 0;
            foreach (ObjectId id in sel.Value.GetObjectIds())
            {
                if (++scanned > ScanCap) break;
                if (tr.GetObject(id, OpenMode.ForRead) is not Entity entity) continue;
                var parsed = ReadBindingXData(entity);
                if (parsed != null) return parsed;
            }
            tr.Commit();
            return null;
        }
        catch (System.Exception)
        {
            return null;
        }
    }

    private static (string LinkId, string? InpPath)? ReadBindingXData(Entity entity)
    {
        using ResultBuffer? rb = entity.GetXDataForApplication(XDataApp);
        if (rb == null) return null;
        var tokens = rb.AsArray().Select(value => new CnxToken(value.TypeCode, value.Value as string)).ToArray();
        try
        {
            var tags = ConduitTags.Read(tokens);
            return tags.LinkId is string link ? (link, tags.InpPath) : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static void ApplyHighlight(Document doc, HighlightSession session, IReadOnlyList<string> linkIds)
    {
        string? o09Key = EnsureO09Selection();
        if (o09Key == null) return;

        var ed = doc.Editor;
        var prev = ed.SelectImplied();
        session.PreviousSelection = prev.Status == PromptStatus.OK && prev.Value != null
            ? prev.Value.GetObjectIds() : Array.Empty<ObjectId>();

        var wanted = new HashSet<string>(linkIds, StringComparer.Ordinal);
        var matches = new List<ObjectId>();
        var filter = new SelectionFilter(new[]
            { new TypedValue((int)DxfCode.ExtendedDataRegAppName, XDataApp) });
        PromptSelectionResult found;
        try
        {
            found = ed.SelectAll(filter);
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage("\n빠이프: 호스트 선택 필터 미지원 — 하이라이트 도면 변경 없음 (" + ex.Message + ")\n");
            return;
        }
        if (found.Status == PromptStatus.OK && found.Value != null)
        {
            using var tr = doc.TransactionManager.StartTransaction();
            int scanned = 0;
            foreach (ObjectId id in found.Value.GetObjectIds())
            {
                if (++scanned > ScanCap) break;
                if (matches.Count >= ScanCap) break;
                if (tr.GetObject(id, OpenMode.ForRead) is not Entity entity) continue;
                var parsed = ReadBindingXData(entity);
                if (parsed != null && wanted.Contains(parsed.Value.LinkId)) matches.Add(id);
            }
            tr.Commit();
        }
        if (matches.Count == 0)
        {
            ed.WriteMessage("\n빠이프: 선택된 관로에서 연결 속성(XData)을 찾지 못했습니다.\n");
            return;
        }
        ed.SetImpliedSelection(matches.ToArray());
        session.AppliedIds = matches.ToArray();
        session.Applied = true;
        session.O09Key = o09Key;
        ed.WriteMessage($"\n빠이프: 후속 관로 {matches.Count}개 하이라이트(임시 뷰, 창 종료 시 O09 정책으로 복구)\n");
    }

    private static string? EnsureO09Selection()
    {
        var store = new FeatureOptionsStore(OptionsPath);
        var load = store.Load();
        if (load.State == OptionsLoadState.Corrupt)
            throw new InvalidOperationException("옵션 저장소 손상 — 하이라이트 적용 불가: " + load.Diagnostic);
        if (store.TryGet("G-330", "O09", out var sel) && sel != null) return sel.AlternativeKey;
        var option = OptionLedger.Find("O09")
            ?? throw new InvalidOperationException("O09 원장 항목 없음");
        var picker = new OptionChoiceWindow(option);
        WindowHost.ShowModal(picker);
        string? key = picker.SelectedKey;
        if (key == null) return null;
        store.Set("G-330", "O09", key, DateTimeOffset.UtcNow);
        store.Save();
        return key;
    }

    private static void RestoreView(Document doc, HighlightSession session)
    {
        if (!session.Applied || session.AppliedIds == null) return;
        try
        {
            var ed = doc.Editor;
            var current = ed.SelectImplied();
            ObjectId[] currentIds = current.Status == PromptStatus.OK && current.Value != null
                ? current.Value.GetObjectIds() : Array.Empty<ObjectId>();
            bool unchanged = SameSet(currentIds, session.AppliedIds);
            if (session.O09Key == "RESTORE_CHANGED_FIELDS_IF_UNCHANGED_SINCE")
            {
                if (unchanged)
                {
                    RestorePrevious(ed, session.PreviousSelection);
                    ed.WriteMessage("\n빠이프: 임시 하이라이트 해제 — 이전 선택 복구(O09)\n");
                }
                else ed.WriteMessage("\n빠이프: 사용자가 선택을 변경함 — 복구 생략(후속 변경 보존, O09)\n");
            }
            else
            {
                if (unchanged)
                {
                    RestorePrevious(ed, session.PreviousSelection);
                    ed.WriteMessage("\n빠이프: 뷰 불일치 없음 — 이전 선택 복구 보고(O09 REPORT_DIVERGENCE)\n");
                }
                else ed.WriteMessage("\n빠이프: 뷰 불일치 보고 — 하이라이트 후 선택 변경 감지, 덮어쓰지 않음(O09 REPORT_DIVERGENCE)\n");
            }
        }
        catch (System.Exception ex)
        {
            CommandDispatch.ReportError("뷰 복구 실패(수동 복구 필요): " + ex.Message);
        }
        finally
        {
            session.Applied = false;
        }
    }

    private static void RestorePrevious(Editor ed, ObjectId[]? previous)
    {
        if (previous != null && previous.Length > 0) ed.SetImpliedSelection(previous);
        else ed.SetImpliedSelection((ObjectId[])null!);
    }

    private static bool SameSet(ObjectId[] a, ObjectId[] b)
    {
        if (a.Length != b.Length) return false;
        var set = new HashSet<ObjectId>(a);
        foreach (var id in b) if (!set.Contains(id)) return false;
        return true;
    }

    private sealed class HighlightSession
    {
        public ObjectId[]? PreviousSelection;
        public ObjectId[]? AppliedIds;
        public bool Applied;
        public string? O09Key;
    }
}
