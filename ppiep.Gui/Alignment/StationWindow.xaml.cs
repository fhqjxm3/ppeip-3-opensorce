using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class StationWindow : Window
{
    public StationWindow()
    {
        InitializeComponent();
        NoteText.Text = StationTemplate.Note;
        BundlePath.TextChanged += (_, _) => ClearResult();
        LabelText.TextChanged += (_, _) => ClearResult();
    }

    private void BrowseBundle_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "검토 번들 ZIP 선택",
            Filter = "ZIP 번들 (*.zip)|*.zip|모든 파일 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true) BundlePath.Text = dlg.FileName;
    }

    private void Run_Click(object sender, RoutedEventArgs e)
    {
        ClearResult();
        ErrorText.Text = "";
        try
        {
            byte[] bundle = ReadRequired(BundlePath.Text, "검토 번들 ZIP");
            var labels = BundleInputs.ParseStationLabels(LabelText.Text);

            var dlg = new SaveFileDialog
            {
                Title = "측점 표기 템플릿 JSON 저장",
                Filter = "JSON 템플릿 (*.json)|*.json",
                FileName = "station_template.json",
                OverwritePrompt = false
            };
            if (dlg.ShowDialog() != true) return;

            var (output, receiptJson) = StationTemplate.MakeTemplate(bundle, labels);

            string receiptPath = ReviewOutput.SaveNew(dlg.FileName, output, Encoding.UTF8.GetBytes(receiptJson));

            FillReceipt(receiptJson, dlg.FileName, receiptPath);
            NoteText.Text = StationTemplate.Note;
            MessageBox.Show(this,
                "측점 템플릿 생성이 완료되었습니다.\n저장 위치: " + dlg.FileName + "\n상세 내역 파일: " + receiptPath,
                "빠이프", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ClearResult();
            ErrorText.Text = "측점 템플릿 생성 실패: " + ex.Message;
            MessageBox.Show(this, ex.Message, "빠이프 — 입력 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static byte[] ReadRequired(string path, string label)
        => InputGuards.ReadFileBounded(path, InputGuards.MaxBundleZipBytes, label);

    private void FillReceipt(string receiptJson, string templatePath, string receiptPath)
    {
        using var doc = JsonDocument.Parse(receiptJson);
        var r = doc.RootElement;
        string status = r.GetProperty("status").GetString() ?? "";
        int visits = r.GetProperty("visit_count").GetInt32();
        int labels = r.GetProperty("label_count").GetInt32();
        SumStatus.Text = status == "NEW_STATION_TEMPLATE" ? "상태: 정상 생성 완료" : "상태: " + status;
        SumStatus.Foreground = status == "NEW_STATION_TEMPLATE" ? Brushes.Green : Brushes.Firebrick;
        SumVisits.Text = "측점·절점 수: " + visits;
        SumLabels.Text = "측점 표기: " + labels;
        SumOutput.Text = "저장 파일: " + templatePath;
        ReceiptText.Text = string.Join(Environment.NewLine, new[]
        {
            $"처리 상태: {(status == "NEW_STATION_TEMPLATE" ? "정상 생성 완료" : status)}",
            $"측점·절점 수: {visits}개소",
            $"측점 표기: {labels}건",
            $"저장 파일: {templatePath}",
            $"상세 내역: {receiptPath}",
        });
    }

    private void ClearResult()
    {
        SumStatus.Text = SumVisits.Text = SumLabels.Text = SumOutput.Text = "";
        ReceiptText.Text = "";
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        BundlePath.Text = "";
        LabelText.Text = "0 0+000\n1 0+050\n2 0+100";
        ClearResult();
        ErrorText.Text = "";
        NoteText.Text = StationTemplate.Note;
    }
}
