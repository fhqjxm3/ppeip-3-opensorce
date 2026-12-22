using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwDb = ZwSoft.ZwCAD.DatabaseServices;
using ZwEd = ZwSoft.ZwCAD.EditorInput;
using ZwRt = ZwSoft.ZwCAD.Runtime;

namespace ppiep.Cad.ZWCAD;

public sealed class CnxCommand
{
    [ZwRt.CommandMethod("PPCONDUITNUMBER")]
    public void Run()
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;
        var db = doc.Database;
        var space = db.CurrentSpaceId;
        try
        {
            var options = new ZwEd.PromptEntityOptions("\n관번호를 기록할 폴리선을 선택하세요: ");
            options.SetRejectMessage("\n관로 폴리선을 선택하세요.");
            options.AddAllowedClass(typeof(ZwDb.Polyline), true);
            options.AddAllowedClass(typeof(ZwDb.Polyline2d), true);
            options.AddAllowedClass(typeof(ZwDb.Polyline3d), true);
            var pick = ed.GetEntity(options);
            if (pick.Status != ZwEd.PromptStatus.OK) return;
            var id = pick.ObjectId;

            string handle, revision;
            CnxToken[] originalTokens;
            CnxIdentity originalIdentity;
            CnxTarget[] others;
            ZwDb.TypedValue[] initialData;
            ZwDb.TypedValue[] initialOwned;
            using (var read = db.TransactionManager.StartTransaction())
            {
                var entity = ReadTarget(read, id, space);
                handle = entity.Handle.ToString();
                initialData = ReadAll(entity);
                initialOwned = ReadApp(entity);
                originalTokens = Tokens(initialOwned);
                originalIdentity = ConduitTags.Read(originalTokens);
                revision = Revision(entity, initialData);
                others = ReadCandidates(read, db, id).Concat(new[] { View(handle, revision, initialData, originalIdentity) }).ToArray();
            }

            var request = new CnxRequest(handle, revision, revision, originalIdentity.Network ?? "", originalIdentity.Label ?? "",
                originalIdentity.LinkId ?? "", ConduitTags.Schema, new[] { ConduitTags.App }, 0, others);
            var window = new CnxWindow(request, changes =>
            {
                var changed = BuildGroup(initialOwned, changes);
                RequireCapacity(ForeignValues(initialData, ConduitTags.App).Concat(changed));
            });
            WindowHost.ShowModal(window);
            var approved = window.Approved;
            if (approved == null) return;
            if (!ReferenceEquals(doc, ZwApp.DocumentManager.MdiActiveDocument) || db.CurrentSpaceId != space)
                throw new InvalidOperationException("도면 또는 작업 공간이 바뀌었습니다.");

            using var write = db.TransactionManager.StartTransaction();
            var target = ReadTarget(write, id, space);
            var before = ReadAll(target);
            var owned = ReadApp(target);
            var identity = ConduitTags.Read(Tokens(owned));
            string actual = Revision(target, before);
            var check = ConduitNumberEngine.Run(approved with
            {
                ActualRevision = actual,
                OtherEntities = ReadCandidates(write, db, id).Concat(new[] { View(handle, actual, before, identity) }).ToArray()
            });
            if (check.Errors.Count != 0) throw new InvalidOperationException(check.Errors[0]);

            using var stored = target.GetXDataForApplication(ConduitHydraulicData.App);
            if (stored != null)
            {
                var hydraulic = ConduitHydraulicData.Read(stored.AsArray().Select(SpeCommand.CaptureField).ToArray());
                if (hydraulic != null && hydraulic.LinkId != approved.StableLinkId)
                    throw new InvalidOperationException("수리 변경값이 저장된 관로는 고정 링크 ID를 바꿀 수 없습니다.");
            }

            var replacement = BuildGroup(owned, approved);
            WriteOwnedGroup(write, db, target, ConduitTags.App, replacement);

            write.Commit();
            ed.WriteMessage($"\n관번호를 기록했습니다. {approved.Label} · {approved.StableLinkId} · {approved.NetworkScope} · 객체 {handle}");
        }
        catch (Exception ex)
        {
            ed.WriteMessage("\n관번호를 기록하지 못했습니다. " + ex.Message);
        }
    }

    internal static ZwDb.Entity ReadTarget(ZwDb.Transaction tr, ZwDb.ObjectId id, ZwDb.ObjectId space)
    {
        var entity = (ZwDb.Entity)tr.GetObject(id, ZwDb.OpenMode.ForRead);
        var layer = (ZwDb.LayerTableRecord)tr.GetObject(entity.LayerId, ZwDb.OpenMode.ForRead);
        var owner = (ZwDb.BlockTableRecord)tr.GetObject(space, ZwDb.OpenMode.ForRead);
        if (entity.OwnerId != space || !owner.IsLayout || layer.IsLocked || layer.IsDependent)
            throw new InvalidOperationException("현재 작업 공간에서 잠겨 있지 않은 폴리선을 선택하세요.");
        return entity;
    }

    private static IEnumerable<CnxTarget> ReadCandidates(ZwDb.Transaction tr, ZwDb.Database db, ZwDb.ObjectId selected)
    {
        var table = (ZwDb.BlockTable)tr.GetObject(db.BlockTableId, ZwDb.OpenMode.ForRead);
        foreach (ZwDb.ObjectId blockId in table)
        {
            var block = (ZwDb.BlockTableRecord)tr.GetObject(blockId, ZwDb.OpenMode.ForRead);
            if (!block.IsLayout) continue;
            foreach (ZwDb.ObjectId id in block)
            {
                if (id == selected || tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity entity)
                    continue;
                var group = ReadApp(entity);
                var tokens = Tokens(group);
                if (ConduitTags.HeaderIndex(tokens) < 0) continue;
                var identity = ConduitTags.Read(tokens);
                yield return View(entity.Handle.ToString(), "", Array.Empty<ZwDb.TypedValue>(), identity);
            }
        }
    }

    private static CnxTarget View(string handle, string revision, ZwDb.TypedValue[] values, CnxIdentity identity)
    {
        var fields = identity.Fields.Select(f => new CnxEntry(ConduitTags.App, 1000, f.Value, false, f.Role)).ToList();
        string app = "";
        int appIndex = 0;
        foreach (var value in values)
        {
            if (value.TypeCode == 1001)
            {
                app = value.Value as string ?? "";
                appIndex = 0;
            }
            else appIndex++;
            if (app == ConduitTags.App && (appIndex == 0 || identity.Fields.Any(f => f.Index == appIndex))) continue;
            var field = SpeCommand.CaptureField(value);
            fields.Add(new CnxEntry(app, field.Code, field.Value, true));
        }
        return new CnxTarget(handle, revision, fields);
    }

    private static ZwDb.TypedValue[] BuildGroup(ZwDb.TypedValue[] original, CnxRequest request)
    {
        var tokens = Tokens(original);
        var changed = ConduitTags.Change(tokens, request.Label, request.StableLinkId, request.NetworkScope);
        return changed.Select((value, index) => index < tokens.Length && value == tokens[index]
            ? original[index] : new ZwDb.TypedValue(value.Code, value.Text!)).ToArray();
    }

    private static CnxToken[] Tokens(IEnumerable<ZwDb.TypedValue> values) =>
        values.Select(value => new CnxToken(value.TypeCode, value.Value as string)).ToArray();

    internal static ZwDb.TypedValue[] ReadAll(ZwDb.Entity entity)
    {
        using var data = entity.XData;
        return data?.AsArray() ?? Array.Empty<ZwDb.TypedValue>();
    }

    private static ZwDb.TypedValue[] ReadApp(ZwDb.Entity entity)
    {
        using var data = entity.GetXDataForApplication(ConduitTags.App);
        return data?.AsArray() ?? Array.Empty<ZwDb.TypedValue>();
    }

    private static IEnumerable<ZwDb.TypedValue> ForeignValues(IEnumerable<ZwDb.TypedValue> values, string app)
    {
        bool owned = false;
        foreach (var value in values)
        {
            if (value.TypeCode == 1001) owned = string.Equals(value.Value as string, app, StringComparison.Ordinal);
            if (!owned) yield return value;
        }
    }

    private static IEnumerable<SpeField> Signature(IEnumerable<ZwDb.TypedValue> values) => values.Select(SpeCommand.CaptureField);

    internal static string Revision(ZwDb.Entity entity, ZwDb.TypedValue[] values) =>
        SwmmSnapshotParser.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(new
        {
            handle = entity.Handle.ToString(), layer = entity.LayerId.ToString(), owner = entity.OwnerId.ToString(), xdata = Signature(values).ToArray()
        }));

    private static void RequireCapacity(IEnumerable<ZwDb.TypedValue> values)
    {
        long payload = values.Sum(value => 2L + (value.Value switch
        {
            string s => Encoding.UTF8.GetByteCount(s),
            byte[] bytes => bytes.Length,
            short => 2, int => 4, double => 8,
            _ when value.TypeCode >= 1010 && value.TypeCode <= 1013 => 24,
            _ when value.TypeCode == 1005 => 8,
            _ => 0
        }));
        if (payload >= 16384)
            throw new InvalidOperationException("기존 데이터와 새 관로 정보의 크기가 객체당 XData 한도를 넘습니다.");
    }

    internal static void WriteOwnedGroup(ZwDb.Transaction tr, ZwDb.Database db, ZwDb.Entity target, string app,
        ZwDb.TypedValue[] replacement)
    {
        var foreign = ForeignValues(ReadAll(target), app).ToArray();
        RequireCapacity(foreign.Concat(replacement));
        EnsureApp(tr, db, app);
        target.UpgradeOpen();
        using (var buffer = new ZwDb.ResultBuffer(replacement))
            target.XData = buffer;
        using var readBack = target.GetXDataForApplication(app);
        if (readBack == null || !Signature(readBack.AsArray()).SequenceEqual(Signature(replacement)) ||
            !Signature(ForeignValues(ReadAll(target), app)).SequenceEqual(Signature(foreign)))
            throw new InvalidOperationException("기록한 관로 정보 또는 다른 앱의 데이터를 확인할 수 없습니다.");
    }

    private static void EnsureApp(ZwDb.Transaction tr, ZwDb.Database db, string app)
    {
        var apps = (ZwDb.RegAppTable)tr.GetObject(db.RegAppTableId, ZwDb.OpenMode.ForRead);
        if (apps.Has(app)) return;
        apps.UpgradeOpen();
        using var record = new ZwDb.RegAppTableRecord { Name = app };
        apps.Add(record);
        tr.AddNewlyCreatedDBObject(record, true);
    }
}
