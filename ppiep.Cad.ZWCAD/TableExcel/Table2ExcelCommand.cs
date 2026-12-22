using System;
using System.Collections.Generic;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Runtime;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.Table2ExcelCommand))]

namespace ppiep.Cad.ZWCAD;

public class Table2ExcelCommand
{
    private static Table2ExcelWindow? _activeWindow;

    [CommandMethod("PPTABLE2EXCEL")]
    public void Run() => CommandGuard.Run(RunCore, CommandDispatch.ReportError);

    private void RunCore()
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

        var db = doc.Database;
        string sourceRevision = SwmmSnapshotParser.Sha256Hex(
            System.Text.Encoding.UTF8.GetBytes((db.Filename ?? "(미저장)") + "|table2excel"));
        var window = new Table2ExcelWindow(string.Empty, sourceRevision);
        window.PickTargetPath = TargetPathPrompt.For("Table2Excel 대상(신규 또는 기존 범위 — 창에서 명시)", "Excel 파일 (*.xlsx)|*.xlsx");
        window.RequestSelectTable = onSelected =>
        {
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                try
                {
                    onSelected(SelectTableFromDoc(activeDoc), null);
                }
                catch (System.Exception ex)
                {
                    onSelected(null, ex.Message);
                }
            });
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            var active = Application.DocumentManager.MdiActiveDocument;
            if (active != null)
            {
                if (window.LossCount != null)
                    active.Editor.WriteMessage("\n빠이프: 완료 — 손실원장 " + window.LossCount + "건(도면 보존)\n");
                else
                    active.Editor.WriteMessage("\n빠이프: 미출력 — 도면 변경 없음\n");
            }
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static TableSnapshot? SelectTableFromDoc(Document doc)
    {
        var db = doc.Database;
        var selection = doc.Editor.GetSelection(
            new PromptSelectionOptions { MessageForAdding = "\n출력할 CAD TABLE을 선택하세요" },
            new SelectionFilter(new[] { new TypedValue((int)DxfCode.Start, "ACAD_TABLE") }));
        if (selection.Status != PromptStatus.OK) return null;
        var ids = selection.Value.GetObjectIds();
        if (ids.Length != 1)
        {
            doc.Editor.WriteMessage("\n빠이프: TABLE 1건만 선택하세요(다중 미지원).\n");
            return null;
        }
        using var tr = db.TransactionManager.StartTransaction();
        if (tr.GetObject(ids[0], OpenMode.ForRead) is not Table table) return null;
        var cells = new List<TableCellValue>();
        int numRows = table.Rows.Count, numCols = table.Columns.Count;
        for (int r = 0; r < numRows; r++)
            for (int c = 0; c < numCols; c++)
            {
                bool hasFormula = false; string? formula = null, cache = null; string typeName = "";
                var cell = table.Cells[r, c];
                var contents = cell.Contents;
                string display = contents.Count > 0 ? contents[0].TextString ?? "" : "";
                for (int k = 0; k < contents.Count; k++)
                {
                    var content = contents[k];
                    if (content.HasFormula) { hasFormula = true; formula = content.Formula; }
                    if (cache == null && content.Value != null) cache = content.Value.ToString();
                    if (typeName.Length == 0) typeName = content.DataType.DataType.ToString();
                }
                bool merged = cell.IsMerged == true;
                int mt = r, mb = r, ml = c, mr = c;
                if (merged)
                {
                    var range = cell.GetMergeRange();
                    if (range == null || range.TopRow < 0 || range.TopRow > r || range.BottomRow < r || range.BottomRow >= numRows
                        || range.LeftColumn < 0 || range.LeftColumn > c || range.RightColumn < c || range.RightColumn >= numCols
                        || (range.TopRow == range.BottomRow && range.LeftColumn == range.RightColumn))
                        throw new InvalidOperationException($"TABLE 셀({r + 1},{c + 1})의 병합 범위를 읽을 수 없습니다.");

                    mt = range.TopRow;
                    mb = range.BottomRow;
                    ml = range.LeftColumn;
                    mr = range.RightColumn;
                }
                cells.Add(new TableCellValue(r, c, display, hasFormula, formula, cache, typeName, merged, mt, mb, ml, mr));
            }
        var snapshot = new TableSnapshot(ids[0].Handle.Value.ToString(), numRows, numCols, cells);
        tr.Commit();
        return snapshot;
    }
}
