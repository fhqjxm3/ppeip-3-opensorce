using System;
using System.Collections.Generic;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Runtime;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.NetinpMakerCommand))]

namespace ppiep.Cad.ZWCAD;

public class NetinpMakerCommand
{
    private static NetinpMakerWindow? _activeWindow;

    [CommandMethod("PPNETINPMAKER")]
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

        var window = new NetinpMakerWindow();
        window.RequestSelectGraph = (xapp, xgroup, revision, onSelected) =>
        {
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                onSelected(SelectGraphFromDoc(activeDoc, xapp, xgroup, revision));
            });
        };
        window.PublishSucceeded = _ =>
        {
            CadModelessBridge.Dispatch(activeDoc =>
            {
                activeDoc.Editor.WriteMessage("\n빠이프: INP 내보내기 완료 — 도면/XData 보존(KML 별도)\n");
                DemoHook.DrawApproved(
                    "netinpmaker", "PPNETINPMAKER", "NetinpMaker",
                    new[] { ("nodes", 6.0), ("length", 30.0) },
                    activeDoc.Editor);
            });
        };
        window.RequestOpenHydraulicAnalysis = (inpPath, autoRun, summary) =>
        {
            SwmmRunCommand.OpenWithInput(inpPath, autoRun, summary);
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static (List<NetinpNode> Nodes, List<NetinpLink> Links, string DrawingUuid)? SelectGraphFromDoc(
        Document doc, string xapp, string xgroup, string revision)
    {
        var sel = doc.Editor.GetSelection(
            new PromptSelectionOptions { MessageForAdding = "\n노드(POINT)/링크(폴리선)를 선택하세요" },
            new SelectionFilter(new[] { new TypedValue((int)DxfCode.Start, "POINT,LWPOLYLINE") }));
        if (sel.Status != PromptStatus.OK) return null;
        string uuid = doc.Database.Filename;
        string rev = revision;
        var nodes = new List<NetinpNode>();
        var nodePts = new List<(double X, double Y, string Raw)>();
        var plPending = new List<(NetinpNodeBinding Binding, double X0, double Y0, double XN, double YN, double Glen)>();
        using var tr = doc.Database.TransactionManager.StartTransaction();
        foreach (ObjectId id in sel.Value.GetObjectIds())
        {
            var ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
            if (ent == null) continue;
            string handle = id.Handle.Value.ToString();
            var xdata = new List<XdataGroup>();
            if (!string.IsNullOrWhiteSpace(xapp))
            {
                var rb = ent.GetXDataForApplication(xapp);
                if (rb != null)
                {
                    var vals = new List<string>();
                    foreach (TypedValue tv in rb)
                        if (tv.TypeCode == 1000 && tv.Value is string sv) vals.Add(sv);
                    xdata.Add(new XdataGroup(xapp, string.IsNullOrWhiteSpace(xgroup) ? "ID" : xgroup, vals));
                }
            }
            var binding = new NetinpNodeBinding(handle, handle, uuid, rev, xdata);
            if (ent is DBPoint pt)
            {
                nodes.Add(new NetinpNode(binding, NetinpNodeKind.Junction, 0, pt.Position.X, pt.Position.Y, 0, "", 0));
                nodePts.Add((pt.Position.X, pt.Position.Y, handle));
            }
            else if (ent is Polyline pl && pl.NumberOfVertices >= 2)
            {
                var p0 = pl.GetPoint3dAt(0);
                var pN = pl.GetPoint3dAt(pl.NumberOfVertices - 1);
                double glen = 0;
                for (int i = 1; i < pl.NumberOfVertices; i++)
                {
                    var a = pl.GetPoint3dAt(i - 1); var b = pl.GetPoint3dAt(i);
                    glen += Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
                }
                plPending.Add((binding, p0.X, p0.Y, pN.X, pN.Y, glen));
            }
        }
        tr.Commit();
        var links = new List<NetinpLink>();
        foreach (var p in plPending)
        {
            var (from, to) = NetinpGraphBuilder.ResolveEndpoints(nodePts, p.X0, p.Y0, p.XN, p.YN);
            links.Add(new NetinpLink(p.Binding, NetinpLinkKind.Pipe, from, to, p.Glen, p.Glen, 0, 0, 0, "", "", ""));
        }
        return (nodes, links, uuid);
    }
}
