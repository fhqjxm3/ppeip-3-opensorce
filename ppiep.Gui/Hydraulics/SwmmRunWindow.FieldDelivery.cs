using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class SwmmRunWindow
{
    private void OnRainfallCsv(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = InpBox.Text;
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException("INP 파일이나 샘플을 먼저 선택하세요.");
            string source = SwmmRainfallCsv.ReadModel(path);
            var gauges = SwmmRainfallCsv.ListGages(source);
            if (gauges.Count == 0)
                throw new InvalidDataException("INP에 우량계가 없습니다. 수리해석 모델에서 우량계를 먼저 지정하세요.");

            var panel = new StackPanel { Margin = new Thickness(16) };
            var dialog = new Window
            {
                Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Title = "우량계 강우 CSV", Width = 540, SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Content = panel,
            };
            panel.Children.Add(new Label { Content = "우량계" });
            var picker = new ComboBox
            {
                ItemsSource = gauges.Select(gauge => new ComboBoxItem
                {
                    Tag = gauge, Content = $"{gauge.Id} · {gauge.Format} · {gauge.Unit}",
                }).ToArray(),
                SelectedIndex = 0,
            };
            panel.Children.Add(picker);
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
            panel.Children.Add(details);
            SwmmRainGage Selected() => (SwmmRainGage)((ComboBoxItem)picker.SelectedItem).Tag;
            void ShowDetails()
            {
                var gauge = Selected();
                details.Text = $"해석 기간 {gauge.Start:yyyy-MM-dd HH:mm:ss} ~ {gauge.End:yyyy-MM-dd HH:mm:ss}\n" +
                    $"{gauge.IntervalSeconds}초 간격 · 모델의 날짜와 시각 · 첫 행 timestamp,{gauge.Unit}\n" +
                    "양식의 강우값을 채우세요. 무강우는 0, 소수점은 점(.)을 입력합니다.";
            }
            picker.SelectionChanged += (_, _) => ShowDetails();
            ShowDetails();

            var commands = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
            panel.Children.Add(commands);
            Button ButtonFor(string title)
            {
                var button = new Button { Content = title, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0) };
                commands.Children.Add(button);
                return button;
            }
            ButtonFor("CSV 양식 저장…").Click += (_, _) =>
            {
                try
                {
                    var gauge = Selected();
                    var save = new SaveFileDialog { Filter = "강우 CSV (*.csv)|*.csv", FileName = $"{gauge.Id}_rainfall.csv" };
                    if (save.ShowDialog(dialog) == true)
                        File.WriteAllText(save.FileName, SwmmRainfallCsv.MakeTemplate(gauge), new UTF8Encoding(true));
                }
                catch (Exception ex) { ShowFieldError(dialog, ex); }
            };
            ButtonFor("CSV 가져오기…").Click += (_, _) =>
            {
                try
                {
                    var open = new OpenFileDialog { Filter = "강우 CSV (*.csv)|*.csv" };
                    if (open.ShowDialog(dialog) != true) return;
                    var import = SwmmRainfallCsv.Import(source, Selected().Id, SwmmRainfallCsv.ReadCsv(open.FileName));
                    string total = import.Depth.ToString("0.###", CultureInfo.InvariantCulture);
                    var save = new SaveFileDialog
                    {
                        Title = $"강우 {import.RecordCount}행 · 해석 구간 {total} {import.DepthUnit} · 새 INP 저장",
                        Filter = "수리해석 입력 (*.inp)|*.inp", FileName = Path.GetFileNameWithoutExtension(path) + "_rain.inp",
                        OverwritePrompt = false,
                    };
                    if (save.ShowDialog(dialog) != true) return;
                    if (!Path.GetExtension(save.FileName).Equals(".inp", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("새 INP 파일의 확장자는 .inp이어야 합니다.");
                    if (File.Exists(save.FileName))
                        throw new IOException("이미 있는 파일입니다. 새 INP 이름을 지정하세요.");
                    string staged = save.FileName + ".tmp-" + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.WriteAllText(staged, import.InputText, Encoding.ASCII);
                        File.Move(staged, save.FileName);
                    }
                    finally { if (File.Exists(staged)) File.Delete(staged); }
                    ClearResult();
                    InpBox.Text = save.FileName;
                    KpiSummaryText.Text = $"강우 {import.RecordCount}행 · 해석 구간 {total} {import.DepthUnit} · 새 INP 준비 완료";
                    PreviewText.Text = "새 INP에서 해석을 실행하세요.";
                    dialog.DialogResult = true;
                }
                catch (Exception ex) { ShowFieldError(dialog, ex); }
            };
            ButtonFor("닫기").IsCancel = true;
            HostTheme.AttachWindow(dialog);
            dialog.ShowDialog();
        }
        catch (Exception ex) { ShowFieldError(this, ex); }
    }

    private async void OnExportStudyHandoff(object sender, RoutedEventArgs e)
    {
        var study = _diameterStudy;
        if (study?.Comparison == null) return;
        var dialog = new SaveFileDialog
        {
            Filter = "PPiep 인계 ZIP (*.zip)|*.zip",
            FileName = $"ppiep_수리해석_관경대안_{DateTime.Now:yyyyMMdd_HHmmss}.zip",
            DefaultExt = ".zip",
        };
        if (dialog.ShowDialog(this) != true) return;
        await ProcessHandoff(() => SwmmStudyHandoff.Export(dialog.FileName, study), "인계 ZIP 저장 완료");
    }

    private async void OnVerifyStudyHandoff(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "PPiep 인계 ZIP (*.zip)|*.zip" };
        if (dialog.ShowDialog(this) != true) return;
        await ProcessHandoff(() => SwmmStudyHandoff.Verify(dialog.FileName), "인계 ZIP 검증 완료");
    }

    private async Task ProcessHandoff(Func<SwmmStudyHandoffReceipt> action, string title)
    {
        SetBusyState(true, cancellable: false);
        PreviewText.Text = "인계 파일 SHA-256을 확인하고 있습니다.";
        try
        {
            var receipt = await Task.Run(action);
            PreviewText.Text = $"인계 파일 {receipt.FileCount}개 해시 일치";
            MessageBox.Show(this, $"{receipt.FileCount}개 파일의 SHA-256이 목록과 일치합니다.\n" +
                $"ZIP SHA-256\n{receipt.ZipSha256}", title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            PreviewText.Text = "인계 ZIP 확인 실패";
            ShowFieldError(this, ex);
        }
        finally { SetBusyState(false); }
    }

    private static void ShowFieldError(Window owner, Exception error) =>
        MessageBox.Show(owner, error.Message, "수리해석 입력 및 인계", MessageBoxButton.OK, MessageBoxImage.Warning);
}
