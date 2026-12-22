using System.Windows;
using System.Windows.Controls;
using ppiep.Core;

namespace ppiep.Gui;

public partial class OptionChoiceWindow : Window
{
        public string? SelectedKey { get; private set; }

    public OptionChoiceWindow(LedgerOption option)
    {
        InitializeComponent();
        TopicText.Text = $"{option.OptionId} · {option.Topic}";
        ConstraintText.Text = "제약: " + option.Constraint;
        foreach (var alternative in option.Alternatives)
        {
            var button = new Button
            {
                Content = alternative.Description + "  (" + alternative.Key + ")",
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Tag = alternative.Key,
            };
            button.Click += Choice_Click;
            ChoicesPanel.Children.Add(button);
        }
        var cancel = new Button
        {
            Content = "취소 (효과 미적용)",
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        cancel.Click += (_, _) => { SelectedKey = null; Close(); };
        ChoicesPanel.Children.Add(cancel);
    }

    private void Choice_Click(object sender, RoutedEventArgs e)
    {
        SelectedKey = (string)((Button)sender).Tag;
        Close();
    }
}