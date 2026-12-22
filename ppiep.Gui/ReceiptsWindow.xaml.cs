using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using ppiep.Core;

namespace ppiep.Gui;

public partial class ReceiptsWindow : Window
{
    private sealed class Row
    {
        public string Ts { get; init; } = "";
        public string Feature { get; init; } = "";
        public string Command { get; init; } = "";
        public string State { get; init; } = "";
        public string FirstLine { get; init; } = "";
    }

    public ReceiptsWindow()
    {
        InitializeComponent();
        Refresh();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => Refresh();

    private void Refresh()
    {
        var rows = new List<Row>();
        foreach (var e in ApplyLog.Recent(50))
        {
            rows.Add(new Row
            {
                Ts = ShortTs(e.Timestamp),
                Feature = e.FeatureKey,
                Command = e.Command,
                State = StateOf(e.Receipt),
                FirstLine = ProvenanceLabels.ToKorean(FirstLineOf(e.Receipt)),
            });
        }
        EntryList.ItemsSource = rows;
        CountText.Text = rows.Count + "건";
    }

    private static string ShortTs(string iso)
    {
        if (DateTime.TryParse(iso, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var dt))
            return dt.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return iso.Length > 16 ? iso.Substring(0, 16) : iso;
    }

    private static string StateOf(string receipt)
    {
        foreach (var (token, label) in new[]
                 {
                     ("APPLIED_VERIFIED", "도면 반영 확인"),
                     ("ROLLED_BACK", "원복됨"),
                     ("REFUSED", "적용 거절"),
                     ("NOT_APPLIED", "미반영 (미리보기)"),
                     ("APPLIED_UNVERIFIED", "도면 반영(검증 대기)"),
                 })
            if (receipt.IndexOf(token, StringComparison.Ordinal) >= 0) return label;
        if (receipt.IndexOf("저장 상태: 미반영", StringComparison.Ordinal) >= 0)
            return "미반영 (미리보기)";
        return "기록됨";
    }

    private static string FirstLineOf(string receipt)
    {
        if (string.IsNullOrEmpty(receipt)) return "";
        var line = receipt.Split('\n').FirstOrDefault(l => l.Contains("=")) ?? receipt;
        return line.Trim();
    }
}
