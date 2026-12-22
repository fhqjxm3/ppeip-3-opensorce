using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum ProfileSyncStatus { NoBinding, InSync, DraftDirty, BaselineStale }

public enum WorkbookSwitchPolicy
{
        RetainBinding,
        ExplicitDiscard,
}

public sealed record SessionBinding(
    string SessionId, string WorkbookPath, string WorkbookSha256,
    string SheetName, string BaselineRevision, DateTimeOffset OpenedAt);

public sealed record DraftEntry(
    string CellAddress, string? BaselineValue, string? DraftValue,
    XyCellKind Kind, DateTimeOffset RecordedAt);

public sealed record ProfileCell(string Address, XyCellKind Kind, string? Text, string? Formula);

public sealed class ProfileSessionEngine
{
    private readonly Dictionary<string, ProfileCell> _snapshot = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DraftEntry> _draft = new();

        public SessionBinding? Binding { get; private set; }

        public IReadOnlyList<DraftEntry> Draft => _draft;

        public bool IsDirty => _draft.Count > 0;

        public ProfileSyncStatus Status => Binding == null ? ProfileSyncStatus.NoBinding
        : _baselineStale ? ProfileSyncStatus.BaselineStale
        : IsDirty ? ProfileSyncStatus.DraftDirty : ProfileSyncStatus.InSync;

    private bool _baselineStale;

        public SessionBinding Open(string workbookPath, byte[] workbookBytes, string sheetName)
    {
        if (string.IsNullOrWhiteSpace(sheetName))
            throw new InvalidOperationException("NO_ACTIVE_SHEET: 시트 이름이 비었습니다.");
        var fresh = new Dictionary<string, ProfileCell>(StringComparer.OrdinalIgnoreCase);
        using var ms = new MemoryStream(workbookBytes, writable: false);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheets.FirstOrDefault(w => string.Equals(w.Name, sheetName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"NO_ACTIVE_SHEET: 시트 '{sheetName}' 없음.");
        var sb = new StringBuilder();
        foreach (var cell in ws.CellsUsed().OrderBy(c => c.Address.RowNumber).ThenBy(c => c.Address.ColumnNumber))
        {
            string address = cell.Address.ToStringRelative();
            var pc = ReadCell(address, cell);
            fresh[address] = pc;
            sb.Append(address).Append('=').Append(pc.Kind).Append(':').Append(pc.Text ?? "").Append(':').Append(pc.Formula ?? "").Append('\n');
        }
        string revision = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
        string fileHash = SwmmSnapshotParser.Sha256Hex(workbookBytes);
        _snapshot.Clear();
        foreach (var kv in fresh) _snapshot[kv.Key] = kv.Value;
        _draft.Clear();
        _baselineStale = false;
        Binding = new SessionBinding(Guid.NewGuid().ToString("N"), workbookPath, fileHash, ws.Name, revision, DateTimeOffset.UtcNow);
        return Binding;
    }

        public DraftEntry RecordDraft(string cellAddress, string draftValue)
    {
        if (Binding == null) throw new InvalidOperationException("NO_BINDING: 먼저 워크북을 바인딩하세요.");
        if (string.IsNullOrWhiteSpace(cellAddress)) throw new ArgumentException("셀 주소 필요");
        if (!_snapshot.TryGetValue(cellAddress.Trim(), out var baseline))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(cellAddress.Trim(), @"^[A-Za-z]+[0-9]+$"))
                throw new ArgumentException("셀 주소 형식 오류: " + cellAddress);
            baseline = new ProfileCell(cellAddress.Trim(), XyCellKind.Empty, null, null);
        }
        if (baseline.Kind == XyCellKind.Formula)
            throw new InvalidOperationException("READ_ONLY_FORMULA: 수식 셀은 읽기전용(값 치환 정책은 별도 — 계약 TECH-SYNC-PROFILE-001).");
        if (draftValue == null) throw new ArgumentNullException(nameof(draftValue));
        var entry = new DraftEntry(baseline.Address, baseline.Text, draftValue, baseline.Kind, DateTimeOffset.UtcNow);
        _draft.RemoveAll(d => string.Equals(d.CellAddress, entry.CellAddress, StringComparison.OrdinalIgnoreCase));
        _draft.Add(entry);
        return entry;
    }

        public ProfileSyncStatus CheckSync(byte[] currentWorkbookBytes)
    {
        if (Binding == null) return ProfileSyncStatus.NoBinding;
        string currentRevision = ComputeSheetRevision(currentWorkbookBytes, Binding.SheetName);
        _baselineStale = !string.Equals(currentRevision, Binding.BaselineRevision, StringComparison.Ordinal);
        return Status;
    }

        public SessionBinding? SwitchWorkbook(string newPath, byte[] newBytes, string newSheet, WorkbookSwitchPolicy? policy)
    {
        if (IsDirty && policy == null)
            throw new InvalidOperationException("DIRTY_SESSION: dirty draft 상태 — 전환 정책(보존/명시 폐기)을 명시하세요. 자동 flush 금지.");
        if (policy == WorkbookSwitchPolicy.RetainBinding)
            return Binding;
        return Open(newPath, newBytes, newSheet);
    }

        public void DiscardDraft()
    {
        _draft.Clear();
    }

        public static string ComputeSheetRevision(byte[] workbookBytes, string sheetName)
    {
        using var ms = new MemoryStream(workbookBytes, writable: false);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheets.FirstOrDefault(w => string.Equals(w.Name, sheetName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"NO_ACTIVE_SHEET: 시트 '{sheetName}' 없음.");
        var sb = new StringBuilder();
        foreach (var cell in ws.CellsUsed().OrderBy(c => c.Address.RowNumber).ThenBy(c => c.Address.ColumnNumber))
        {
            var pc = ReadCell(cell.Address.ToStringRelative(), cell);
            sb.Append(pc.Address).Append('=').Append(pc.Kind).Append(':').Append(pc.Text ?? "").Append(':').Append(pc.Formula ?? "").Append('\n');
        }
        return SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static ProfileCell ReadCell(string address, IXLCell cell)
    {
        if (cell.HasFormula)
            return new ProfileCell(address, XyCellKind.Formula, cell.FormulaA1, cell.FormulaA1);
        if (cell.IsEmpty()) return new ProfileCell(address, XyCellKind.Empty, null, null);
        if (cell.DataType == XLDataType.Number)
        {
            double v = cell.GetDouble();
            return new ProfileCell(address, XyCellKind.Number, v.ToString("R", CultureInfo.InvariantCulture), null);
        }
        return new ProfileCell(address, XyCellKind.Text, cell.Value.ToString(), null);
    }
}