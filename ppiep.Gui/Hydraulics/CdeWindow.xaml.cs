using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ppiep.Core;

namespace ppiep.Gui;

public partial class CdeWindow : Window
{
    private readonly ConduitInpReview _model;
    private readonly Func<byte[]> _readSource;
    private ConduitReviewEdit? _reviewed;
    public ConduitReviewEdit? Approved { get; private set; }

    public CdeWindow(ConduitInpReview model, string sourceName, Func<byte[]> readSource)
    {
        _model = model;
        _readSource = readSource;
        InitializeComponent();
        var c = model.Conduit;
        string unit = model.LengthUnit;
        string offsetMode = model.Mode == CdeOffsetMode.DEPTH ? "절점 기준 높이" : "절대 표고";
        InfoText.Text = $"{c.Link.Id} · {c.Link.FromNode} → {c.Link.ToNode}";
        SourceText.Text = $"{sourceName} · {c.Shape} · {offsetMode} ({unit})\n" +
            $"절점 관저고 {Display(model.StartNodeInvert)} / {Display(model.EndNodeInvert)} {unit}\n" +
            $"계산 관저고 {Display(model.InitialEndInvert)} / {Display(model.FinalEndInvert)} {unit}";
        PublishIdLabel.Content = $"새 INP 관로 ID · {model.CurrentPublishedLinkId}";
        StartNodeLabel.Content = $"시작 절점 · {c.Link.FromNode}";
        EndNodeLabel.Content = $"종점 절점 · {c.Link.ToNode}";
        LengthLabel.Content = $"연장 ({unit}) · {Display(c.Length)}";
        RoughnessLabel.Content = $"Manning 조도계수 · {Display(c.Roughness)}";
        WidthLabel.Content = $"{(c.Shape == "CIRCULAR" ? "지름" : "관폭")} ({unit}) · {Display(model.Width)}";
        HeightLabel.Content = $"관높이 ({unit}) · {Display(model.Height)}";
        WidthBox.IsEnabled = model.Width.HasValue;
        HeightLabel.Visibility = HeightBox.Visibility = c.Shape == "CIRCULAR" ? Visibility.Collapsed : Visibility.Visible;
        HeightBox.IsEnabled = model.Height.HasValue;
        InletLabel.Content = $"시작 {offsetMode} · {Display(c.InletOffset)}";
        OutletLabel.Content = $"종점 {offsetMode} · {Display(c.OutletOffset)}";
        ToleranceLabel.Content = $"허용오차 ({unit})";
        var defaults = ConduitEditDefaults.For(model);
        PublishIdBox.Text = defaults.PublishId;
        StartNodeBox.Text = defaults.StartNode;
        EndNodeBox.Text = defaults.EndNode;
        LengthBox.Text = defaults.Length;
        RoughnessBox.Text = defaults.Roughness;
        WidthBox.Text = defaults.Width;
        HeightBox.Text = defaults.Height;
        InletBox.Text = defaults.InletOffset;
        OutletBox.Text = defaults.OutletOffset;
        StartInvertBox.Text = defaults.StartInvert;
        EndInvertBox.Text = defaults.EndInvert;
        ToleranceBox.Text = defaults.Tolerance;
        DatumBox.Text = defaults.Datum;
        PreviewText.Text = "바꿀 값을 입력하고 검토하세요.";
    }

    private void OnPlan(object sender, RoutedEventArgs e)
    {
        _reviewed = null;
        ApplyButton.IsEnabled = false;
        try
        {
            var edit = new ConduitReviewEdit(Parse(LengthBox, "연장"), Parse(RoughnessBox, "조도계수"),
                Parse(InletBox, "시작 단차"), Parse(OutletBox, "종점 단차"), Parse(StartInvertBox, "시작 확인용 관저고"),
                Parse(EndInvertBox, "종점 확인용 관저고"), Parse(WidthBox, "관폭"), Parse(HeightBox, "관높이"),
                DatumBox.Text, Parse(ToleranceBox, "허용오차") ?? throw new ArgumentException("허용오차를 입력하세요."),
                Node(StartNodeBox), Node(EndNodeBox), Node(PublishIdBox));
            var result = _model.Preview(edit, _readSource());
            if (result.Errors.Count > 0)
            {
                ResultBox.Text = string.Join(Environment.NewLine, result.Errors.Select(error =>
                {
                    int separator = error.IndexOf(':');
                    return separator < 0 ? error : error.Substring(separator + 1).TrimStart();
                }));
                PreviewText.Text = "입력을 확인하세요.";
                return;
            }
            ResultBox.Text = result.Changes.Count == 0 ? "변경할 값이 없습니다." :
                string.Join(Environment.NewLine, result.Changes.Select(change =>
                    $"{FieldName(change.Path)}   {change.Before} → {change.After}"));
            if (result.Changes.Count > 0)
            {
                _reviewed = edit;
                ApplyButton.IsEnabled = true;
            }
            PreviewText.Text = "변경 검토 완료";
        }
        catch (Exception ex)
        {
            ResultBox.Text = ex.Message;
            PreviewText.Text = "입력을 확인하세요.";
        }
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        if (ResultBox == null || PreviewText == null) return;
        _reviewed = null;
        if (ApplyButton != null) ApplyButton.IsEnabled = false;
        ResultBox.Clear();
        PreviewText.Text = "변경 내용을 다시 검토하세요.";
    }

    private static double? Parse(TextBox field, string label)
    {
        if (string.IsNullOrWhiteSpace(field.Text)) return null;
        if (double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
            double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return value;
        throw new ArgumentException($"{label}에 숫자를 입력하세요.");
    }

    private static string? Node(TextBox field) => string.IsNullOrWhiteSpace(field.Text) ? null : field.Text.Trim();

    private static string Display(double? value) => value?.ToString("G9", CultureInfo.CurrentCulture) ?? "미지정";
    private static string FieldName(string path) => path switch
    {
        "PUBLISHED_LINK_ID" => "새 INP 관로 ID",
        "START_NODE" => "시작 절점",
        "END_NODE" => "종점 절점",
        "LENGTH" => "연장",
        "ROUGHNESS" => "조도계수",
        "INLET_OFFSET" => "시작 단차",
        "OUTLET_OFFSET" => "종점 단차",
        "WIDTH" => "관폭",
        "HEIGHT" => "관높이",
        "DIAMETER" => "지름",
        _ => path,
    };

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (_reviewed == null) return;
        Approved = _reviewed;
        Close();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
