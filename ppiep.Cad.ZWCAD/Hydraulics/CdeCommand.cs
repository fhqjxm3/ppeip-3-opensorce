using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Win32;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwDb = ZwSoft.ZwCAD.DatabaseServices;
using ZwEd = ZwSoft.ZwCAD.EditorInput;
using ZwRt = ZwSoft.ZwCAD.Runtime;

namespace ppiep.Cad.ZWCAD;

public sealed class CdeCommand
{
    [ZwRt.CommandMethod("PPCONDUITEDIT")]
    public void Run()
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var db = doc.Database;
        var ed = doc.Editor;
        try
        {
            var options = new ZwEd.PromptEntityOptions("\n변경안을 검토할 관로 폴리선을 선택하세요: ");
            var selection = ed.GetEntity(options);
            if (selection.Status != ZwEd.PromptStatus.OK) return;
            var space = db.CurrentSpaceId;

            (ZwDb.Entity Entity, SpeOccurrence Binding, ConduitHydraulicData? Hydraulic, string Revision) ReadSelection(ZwDb.Transaction read)
            {
                if (!ReferenceEquals(doc, ZwApp.DocumentManager.MdiActiveDocument) || db.CurrentSpaceId != space)
                    throw new InvalidOperationException("도면 또는 작업 공간이 바뀌었습니다. 관로를 다시 선택하세요.");
                var entity = CnxCommand.ReadTarget(read, selection.ObjectId, space);
                if (entity is not ZwDb.Polyline && entity is not ZwDb.Polyline2d && entity is not ZwDb.Polyline3d)
                    throw new InvalidOperationException("현재 작업 공간의 관로 폴리선을 선택하세요.");
                using var data = entity.GetXDataForApplication(ConduitTags.App);
                var fields = data?.AsArray().Select(SpeCommand.CaptureField).ToArray() ?? Array.Empty<SpeField>();
                using var owned = entity.GetXDataForApplication(ConduitHydraulicData.App);
                var hydraulic = ConduitHydraulicData.Read(owned?.AsArray().Select(SpeCommand.CaptureField).ToArray() ??
                    Array.Empty<SpeField>());
                return (entity, SwmmPipeWorkbook.Decode(entity.Handle.ToString(), fields), hydraulic,
                    CnxCommand.Revision(entity, CnxCommand.ReadAll(entity)));
            }

            SpeOccurrence bound;
            ConduitHydraulicData? stored;
            string revision;
            using (var read = db.TransactionManager.StartTransaction())
            {
                var initial = ReadSelection(read);
                bound = initial.Binding;
                stored = initial.Hydraulic;
                revision = initial.Revision;
            }
            if (bound.Issue != null || string.IsNullOrEmpty(bound.LinkId))
                throw new InvalidOperationException("선택한 폴리선의 고정 관로 ID를 확인하세요.");
            var dialog = new OpenFileDialog
            {
                Title = $"관로 {bound.LinkId}의 SWMM INP 선택",
                Filter = "SWMM 입력 (*.inp)|*.inp",
                CheckFileExists = true,
                Multiselect = false,
            };
            if (dialog.ShowDialog() != true) return;
            string path = Path.GetFullPath(dialog.FileName);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
                throw new InvalidOperationException("로컬에 저장된 SWMM INP를 선택하세요.");
            if (bound.SourceInpPath != null &&
                (!Path.IsPathRooted(bound.SourceInpPath) ||
                 !string.Equals(Path.GetFullPath(bound.SourceInpPath), path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("선택한 관로에 연결된 INP를 선택하세요.");

            byte[] ReadSource()
            {
                using var read = db.TransactionManager.StartTransaction();
                if (ReadSelection(read).Revision != revision)
                    throw new InvalidOperationException("관로의 연결 정보가 바뀌었습니다. 다시 선택하세요.");
                return File.ReadAllBytes(path);
            }

            stored?.RequireSourcePath(path);
            var model = ConduitInpReview.Open(ReadSource(), bound.LinkId, stored);
            var window = new CdeWindow(model, Path.GetFileName(path), ReadSource);
            WindowHost.ShowModal(window);
            if (window.Approved is not ConduitReviewEdit approved) return;

            using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var bytes = new MemoryStream();
            source.CopyTo(bytes);
            var currentBytes = bytes.ToArray();
            var networkEdits = ReadNetworkEdits(doc, path, model.SourceRevision);
            var aliases = networkEdits.Where(change => change.LinkId == bound.LinkId).ToArray();
            if (aliases.Length > (stored == null ? 0 : 1) || aliases.Any(change => change != stored))
                throw new InvalidOperationException("같은 고정 관로 ID의 변경값이 다른 객체에 있습니다. 변경값이 있는 객체를 선택하세요.");
            var dataToWrite = model.PrepareWrite(approved, currentBytes) with
            {
                SourceKey = ConduitHydraulicData.PathKey(path),
            };
            if (dataToWrite.PublishedLinkId != null)
                SwmmDrawingInp.Build(currentBytes, networkEdits.Where(change => change.LinkId != bound.LinkId).Append(dataToWrite));
            var encoded = dataToWrite.Write();
            using var write = db.TransactionManager.StartTransaction();
            var target = ReadSelection(write);
            if (target.Revision != revision)
                throw new InvalidOperationException("미리 보기 이후 관로가 바뀌었습니다. 다시 선택하세요.");
            var native = encoded.Select(field => new ZwDb.TypedValue(field.Code, field.Code == 1040
                ? (object)double.Parse(field.Value, CultureInfo.InvariantCulture) : field.Value)).ToArray();
            CnxCommand.WriteOwnedGroup(write, db, target.Entity, ConduitHydraulicData.App, native);
            write.Commit();
            ed.WriteMessage($"\n관로 {bound.LinkId}의 변경값을 도면에 기록했습니다. 수리 결과를 다시 계산하세요.");
        }
        catch (Exception ex)
        {
            ed.WriteMessage("\n관로 변경을 완료하지 못했습니다. " + ex.Message);
        }
    }

    internal static IReadOnlyList<ConduitHydraulicData> ReadNetworkEdits(
        ZwSoft.ZwCAD.ApplicationServices.Document doc, string path, string sourceRevision)
    {
        var space = doc.Database.CurrentSpaceId;
        var filter = new ZwEd.SelectionFilter(new[] { new ZwDb.TypedValue(1001, ConduitHydraulicData.App) });
        var found = doc.Editor.SelectAll(filter);
        if (found.Status != ZwEd.PromptStatus.OK || found.Value == null)
            return Array.Empty<ConduitHydraulicData>();

        string sourceKey = ConduitHydraulicData.PathKey(path);
        var changes = new List<ConduitHydraulicData>();
        using var read = doc.Database.TransactionManager.StartTransaction();
        foreach (var id in found.Value.GetObjectIds())
        {
            if (read.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity entity || entity.OwnerId != space) continue;
            using var raw = entity.GetXDataForApplication(ConduitHydraulicData.App);
            if (raw == null) continue;
            var saved = ConduitHydraulicData.Read(raw.AsArray().Select(SpeCommand.CaptureField).ToArray());
            if (saved == null || (saved.SourceKey != null && saved.SourceKey != sourceKey) ||
                (saved.SourceKey == null && saved.SourceRevision != sourceRevision)) continue;

            using var identity = entity.GetXDataForApplication(ConduitTags.App);
            var binding = SwmmPipeWorkbook.Decode(entity.Handle.ToString(), identity?.AsArray().Select(SpeCommand.CaptureField).ToArray()
                ?? Array.Empty<SpeField>());
            if (binding.LinkId != saved.LinkId)
                throw new InvalidOperationException("도면의 고정 관로 ID와 저장된 변경값이 일치하지 않습니다.");
            if (binding.SourceInpPath != null && ConduitHydraulicData.PathKey(binding.SourceInpPath) != sourceKey) continue;
            if (saved.SourceRevision != sourceRevision)
                throw new InvalidOperationException($"관로 {saved.LinkId}의 저장된 변경값과 INP 버전이 다릅니다.");
            changes.Add(saved);
        }
        return changes.OrderBy(change => change.LinkId, StringComparer.Ordinal).ToArray();
    }

}
