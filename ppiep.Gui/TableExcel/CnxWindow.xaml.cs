using System;
using System.Linq;
using System.Windows;
using ppiep.Core;

namespace ppiep.Gui;

public partial class CnxWindow : Window
{
    private readonly CnxRequest _request;
    private readonly Action<CnxRequest> _validate;
    private CnxRequest? _preview;
    public CnxRequest? Approved { get; private set; }

    public CnxWindow(CnxRequest request, Action<CnxRequest> validate)
    {
        _request = request;
        _validate = validate;
        InitializeComponent();
        Heading.Text = $"선택한 관로 객체 {request.Handle}";
        NetworkBox.Text = request.NetworkScope;
        LabelBox.Text = request.Label;
        LinkBox.Text = request.StableLinkId;
    }

    private void OnSettingsChanged(object sender, RoutedEventArgs e)
    {
        _preview = null;
        if (ApplyButton == null) return;
        ApplyButton.IsEnabled = false;
        ResultBox.Clear();
        StatusText.Text = "현재 설정으로 미리 보기를 다시 확인하세요.";
    }

    private void OnPlan(object sender, RoutedEventArgs e)
    {
        _preview = null;
        ApplyButton.IsEnabled = false;
        ResultBox.Clear();
        try
        {
            var request = _request with { NetworkScope = NetworkBox.Text.Trim(), Label = LabelBox.Text.Trim(), StableLinkId = LinkBox.Text.Trim() };
            var plan = ConduitNumberEngine.Run(request);
            if (plan.Errors.Count != 0)
            {
                StatusText.Text = "입력값과 도면을 확인하세요.";
                ResultBox.Text = string.Join(Environment.NewLine, plan.Errors.Select(error =>
                {
                    int separator = error.IndexOf(": ", StringComparison.Ordinal);
                    return separator < 0 ? error : error.Substring(separator + 2);
                }));
                return;
            }

            _validate(request);
            _preview = request;
            ResultBox.Text = string.Join(Environment.NewLine, plan.Writes.Select(w =>
                $"{Field(w.Name)} · {(w.OldValue.Length == 0 ? "공란" : w.OldValue)} → {w.NewValue}"));
            ApplyButton.IsEnabled = plan.Writes.Any(w => w.OldValue != w.NewValue);
            StatusText.Text = ApplyButton.IsEnabled ? "변경 내용을 확인하고 기록하세요." : "바뀌는 항목이 없습니다.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private static string Field(string role) => role == "LABEL" ? "표시 관번호" : role == "LINK" ? "고정 링크 ID" : "관망 이름";

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (_preview == null || !ApplyButton.IsEnabled) return;
        Approved = _preview;
        DialogResult = true;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
