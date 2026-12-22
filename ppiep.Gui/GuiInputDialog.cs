using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace ppiep.Gui;

public enum GuiFieldKind
{
    Text,
    Number,
    Combo,
    EditableCombo,
    OpenFile,
    SaveFile,
}

public sealed record GuiFieldSpec(
    string Key,
    string Label,
    GuiFieldKind Kind = GuiFieldKind.Text,
    string DefaultValue = "",
    IReadOnlyList<string>? Choices = null,
    string? FileFilter = null,
    bool Required = false,
    string? Hint = null);

public sealed class GuiInputDialog : Window
{
    private readonly IReadOnlyList<GuiFieldSpec> _fields;
    private readonly Dictionary<string, Func<string>> _readers = new(StringComparer.Ordinal);
    private readonly TextBlock _errorText;

    public bool Confirmed { get; private set; }
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    public GuiInputDialog(string title, string subtitle, IReadOnlyList<GuiFieldSpec> fields)
    {
        _fields = fields ?? throw new ArgumentNullException(nameof(fields));

        Title = title;
        Width = 480;
        MinWidth = 380;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Malgun Gothic, Segoe UI");
        FontSize = 12;
        SetResourceReference(BackgroundProperty, "Host.Bg");
        SetResourceReference(ForegroundProperty, "Host.Text");

        var root = new DockPanel { Margin = new Thickness(14) };

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = new TextBlock
            {
                Text = subtitle,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 0, 10),
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
            DockPanel.SetDock(sub, Dock.Top);
            root.Children.Add(sub);
        }

        var bottomStack = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        _errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 6),
            Visibility = Visibility.Collapsed,
        };
        _errorText.SetResourceReference(TextBlock.ForegroundProperty, "Host.WarningText");
        bottomStack.Children.Add(_errorText);

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var okBtn = new Button
        {
            Content = "확인",
            Width = 84,
            Height = 28,
            IsDefault = true,
            Margin = new Thickness(0, 0, 8, 0),
        };
        okBtn.Click += OnConfirm;
        var cancelBtn = new Button
        {
            Content = "취소",
            Width = 76,
            Height = 28,
            IsCancel = true,
        };
        cancelBtn.Click += (_, _) =>
        {
            Confirmed = false;
            Close();
        };
        btnRow.Children.Add(okBtn);
        btnRow.Children.Add(cancelBtn);
        bottomStack.Children.Add(btnRow);
        DockPanel.SetDock(bottomStack, Dock.Bottom);
        root.Children.Add(bottomStack);

        var formStack = new StackPanel();
        Control? firstInput = null;
        foreach (GuiFieldSpec field in _fields)
        {
            var rowPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var lbl = new TextBlock
            {
                Text = field.Required ? field.Label + " *" : field.Label,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 3),
            };
            rowPanel.Children.Add(lbl);

            Control inputControl = BuildFieldControl(field);
            firstInput ??= inputControl;
            rowPanel.Children.Add(inputControl);

            if (!string.IsNullOrWhiteSpace(field.Hint))
            {
                var hint = new TextBlock
                {
                    Text = field.Hint,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0),
                };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
                rowPanel.Children.Add(hint);
            }

            formStack.Children.Add(rowPanel);
        }

        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 400,
            Content = formStack,
        };
        root.Children.Add(scroller);
        Content = root;

        Loaded += (_, _) => firstInput?.Focus();
    }

    private Control BuildFieldControl(GuiFieldSpec field)
    {
        switch (field.Kind)
        {
            case GuiFieldKind.Combo:
            case GuiFieldKind.EditableCombo:
            {
                var cb = new ComboBox
                {
                    IsEditable = field.Kind == GuiFieldKind.EditableCombo,
                    Height = 26,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                if (field.Choices != null)
                {
                    foreach (string ch in field.Choices)
                        cb.Items.Add(ch);
                }
                if (!string.IsNullOrEmpty(field.DefaultValue))
                {
                    int idx = FindMatchingIndex(field.Choices, field.DefaultValue);
                    if (idx >= 0) cb.SelectedIndex = idx;
                    else if (cb.IsEditable) cb.Text = field.DefaultValue;
                    else if (cb.Items.Count > 0) cb.SelectedIndex = 0;
                }
                else if (cb.Items.Count > 0)
                {
                    cb.SelectedIndex = 0;
                }
                _readers[field.Key] = () => cb.IsEditable
                    ? (cb.Text ?? string.Empty).Trim()
                    : (cb.SelectedItem?.ToString() ?? cb.Text ?? string.Empty).Trim();
                return cb;
            }
            case GuiFieldKind.OpenFile:
            case GuiFieldKind.SaveFile:
            {
                var tb = new TextBox
                {
                    Text = field.DefaultValue ?? string.Empty,
                    Height = 26,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                var browse = new Button
                {
                    Content = "찾아보기...",
                    Padding = new Thickness(10, 2, 10, 2),
                    Height = 26,
                    Margin = new Thickness(6, 0, 0, 0),
                };
                browse.Click += (_, _) =>
                {
                    string filter = string.IsNullOrWhiteSpace(field.FileFilter)
                        ? "모든 파일 (*.*)|*.*"
                        : field.FileFilter!;
                    if (field.Kind == GuiFieldKind.OpenFile)
                    {
                        var dlg = new OpenFileDialog { Title = field.Label, Filter = filter, CheckFileExists = true };
                        if (dlg.ShowDialog(this) == true) tb.Text = dlg.FileName;
                    }
                    else
                    {
                        var dlg = new SaveFileDialog { Title = field.Label, Filter = filter };
                        if (dlg.ShowDialog(this) == true) tb.Text = dlg.FileName;
                    }
                };
                var container = new ContentControl();
                var dock = new DockPanel();
                DockPanel.SetDock(browse, Dock.Right);
                dock.Children.Add(browse);
                dock.Children.Add(tb);
                container.Content = dock;
                container.Focusable = false;
                _readers[field.Key] = () => (tb.Text ?? string.Empty).Trim();
                return container;
            }
            default:
            {
                var tb = new TextBox
                {
                    Text = field.DefaultValue ?? string.Empty,
                    Height = 26,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                _readers[field.Key] = () => (tb.Text ?? string.Empty).Trim();
                return tb;
            }
        }
    }

    private static int FindMatchingIndex(IReadOnlyList<string>? choices, string target)
    {
        if (choices == null) return -1;
        for (int i = 0; i < choices.Count; i++)
        {
            if (string.Equals(choices[i], target, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        _errorText.Visibility = Visibility.Collapsed;
        _errorText.Text = string.Empty;
        Values.Clear();

        foreach (GuiFieldSpec field in _fields)
        {
            string val = _readers.TryGetValue(field.Key, out var reader) ? reader() : string.Empty;
            if (field.Required && string.IsNullOrWhiteSpace(val))
            {
                ShowError($"'{field.Label}' 항목을 입력하거나 선택하세요.");
                return;
            }
            if (field.Kind == GuiFieldKind.Number && !string.IsNullOrWhiteSpace(val))
            {
                if (!double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                {
                    ShowError($"'{field.Label}' 항목은 숫자로 입력해야 합니다.");
                    return;
                }
            }
            Values[field.Key] = val;
        }

        Confirmed = true;
        Close();
    }

    private void ShowError(string message)
    {
        _errorText.Text = message;
        _errorText.Visibility = Visibility.Visible;
    }
}
