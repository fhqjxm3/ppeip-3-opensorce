using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public sealed record HostColors(
    string Bg, string Card, string Border, string Text, string SubText,
    string Hover, string Pressed, string Accent, string HeaderBar)
{
    public SolidColorBrush BgBrush => HostTheme.Brush(Bg);
    public SolidColorBrush CardBrush => HostTheme.Brush(Card);
    public SolidColorBrush BorderBrush => HostTheme.Brush(Border);
    public SolidColorBrush TextBrush => HostTheme.Brush(Text);
    public SolidColorBrush SubTextBrush => HostTheme.Brush(SubText);
    public SolidColorBrush AccentBrush => HostTheme.Brush(Accent);
}

public static class HostTheme
{
    private static readonly List<AttachedWindowTheme> AttachedWindows = new();

    private sealed class AttachedWindowTheme
    {
        public AttachedWindowTheme(Window window, bool dark)
        {
            Window = new WeakReference<Window>(window);
            Dark = dark;
        }

        public WeakReference<Window> Window { get; }
        public bool Dark { get; set; }
        public ResourceDictionary? Styles { get; set; }
        public Action<bool>? RefreshPinVisual { get; set; }
    }

        public static readonly DependencyProperty IsPinnedProperty =
        DependencyProperty.RegisterAttached(
            "IsPinned",
            typeof(bool),
            typeof(HostTheme),
            new PropertyMetadata(false, OnIsPinnedPropertyChanged));

    public static event Action<Window, bool>? PinnedChanged;

    public static bool GetIsPinned(Window? window) =>
        window != null && (bool)window.GetValue(IsPinnedProperty);

    public static void SetIsPinned(Window? window, bool value)
    {
        if (window == null) return;
        window.SetValue(IsPinnedProperty, value);
    }

    private static void OnIsPinnedPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Window window) return;
        bool pinned = e.NewValue is bool b && b;
        try
        {
            if (pinned && window.AllowsTransparency && window.IsVisible)
                window.Opacity = HoverOpaqueOpacity;
            AttachedWindowTheme? attached;
            lock (AttachedWindows)
            {
                attached = AttachedWindows.Find(item => item.Window.TryGetTarget(out var w) && ReferenceEquals(w, window));
            }
            attached?.RefreshPinVisual?.Invoke(attached.Dark);
        }
        catch { }
        try { PinnedChanged?.Invoke(window, pinned); }
        catch { }
    }

        public static readonly HostColors Dark = new(
        Bg: "#2D3238", Card: "#272C32", Border: "#4B525B", Text: "#E6E8EB", SubText: "#9AA2AE",
        Hover: "#323840", Pressed: "#46566B", Accent: "#1B69A8", HeaderBar: "#232830");

        public static readonly HostColors Light = new(
        Bg: "#EFEFEF", Card: "#FFFFFF", Border: "#BFC5CE", Text: "#1A1F26", SubText: "#5C6470",
        Hover: "#E2E6EC", Pressed: "#CCCCCC", Accent: "#1B69A8", HeaderBar: "#E3E6EA");

    public static SolidColorBrush Brush(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

        public static bool IsDark(Brush? background)
    {
        if (background is not SolidColorBrush sb) return true;
        var c = sb.Color;
        double lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        return lum < 0.5;
    }

        public static Brush? TryHostBackground()
    {
        try
        {
            var app = System.Windows.Application.Current;
            if (app?.MainWindow is { } mw) return mw.Background;
        }
        catch {  }
        return null;
    }

        public static Brush? RibbonBackground(object? ribbon)
    {
        try
        {
            var pi = ribbon?.GetType().GetProperty("Background");
            return pi?.GetValue(ribbon) as Brush;
        }
        catch { return null; }
    }

        public static bool ResolveHostIsDark() => ResolveHostIsDark(null);

    public static bool ResolveHostIsDark(bool? liveHostIsDark)
    {
        try
        {
            string? envTheme = Environment.GetEnvironmentVariable("PPIEP_THEME");
            if (!string.IsNullOrWhiteSpace(envTheme))
            {
                if (string.Equals(envTheme!.Trim(), "light", StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(envTheme.Trim(), "dark", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch { }

        if (liveHostIsDark.HasValue) return liveHostIsDark.Value;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            bool? zwTheme = TryReadZwcadColorTheme();
            if (zwTheme.HasValue) return zwTheme.Value;

        }

        var bg = TryHostBackground();
        if (bg != null) return IsDark(bg);

        return true;
    }

    private static bool? TryReadZwcadColorTheme()
    {
        foreach (string year in new[] { "2026", "2025", "2024" })
        {
            foreach (string loc in new[] { "ko-KR", "en-US" })
            {
                string profilesPath = $@"Software\ZWSOFT\ZWCAD\{year}\{loc}\Profiles";
                try
                {
                    using RegistryKey? profilesKey = Registry.CurrentUser.OpenSubKey(profilesPath);
                    if (profilesKey == null) continue;

                    string? activeProfile = profilesKey.GetValue("") as string;
                    var candidates = new List<string>();
                    if (!string.IsNullOrWhiteSpace(activeProfile))
                        candidates.Add(activeProfile!);
                    candidates.Add("Default");
                    foreach (string sub in profilesKey.GetSubKeyNames())
                    {
                        if (!candidates.Contains(sub)) candidates.Add(sub);
                    }

                    foreach (string profile in candidates)
                    {
                        using RegistryKey? cfgKey = profilesKey.OpenSubKey($@"{profile}\Config");
                        object? val = cfgKey?.GetValue("COLORTHEME");
                        if (val is int intVal)
                            return intVal == 0;
                        if (val != null && int.TryParse(val.ToString(), out int parsed))
                            return parsed == 0;
                    }
                }
                catch { }
            }
        }
        return null;
    }

        public static HostColors Apply(FrameworkElement root, bool dark)
    {
        var c = dark ? Dark : Light;
        root.Resources["Host.Bg"] = c.BgBrush;
        root.Resources["Host.Card"] = c.CardBrush;
        root.Resources["Host.Border"] = c.BorderBrush;
        root.Resources["Host.Text"] = c.TextBrush;
        root.Resources["Host.SubText"] = c.SubTextBrush;
        root.Resources["Host.Hover"] = Brush(c.Hover);
        root.Resources["Host.Pressed"] = Brush(c.Pressed);
        root.Resources["Host.Accent"] = c.AccentBrush;
        root.Resources["Host.AccentText"] = Brush(dark ? "#34BFF8" : c.Accent);
        root.Resources["Host.HeaderBar"] = Brush(c.HeaderBar);
        root.Resources["Host.LineSoft"] = Brush(dark ? "#383E46" : "#DCE0E6");
        root.Resources["Host.EditBg"] = Brush(dark ? "#1E2228" : "#F8FAFC");
        root.Resources["Host.WarningText"] = Brush(dark ? "#FCD34D" : "#92400E");
        if (root is Control ctl)
        {
            ctl.Background = c.BgBrush;
            ctl.Foreground = c.TextBrush;
        }
        else if (root is Panel panel)
        {
            panel.Background = c.BgBrush;
        }
        return c;
    }

        public static string BuildImplicitStylesXaml(bool dark)
    {
        string bg = dark ? "#2D3238" : "#EFEFEF";
        string ctrlBg = dark ? "#272C32" : "#FFFFFF";
        string cardBg = dark ? "#272C32" : "#FFFFFF";
        string headerBg = dark ? "#232830" : "#E3E6EA";
        string border = dark ? "#4B525B" : "#BFC5CE";
        string ctrlBorder = dark ? "#4B525B" : "#BFC5CE";
        string hover = dark ? "#323840" : "#E2E6EC";
        string pressed = dark ? "#46566B" : "#CCCCCC";
        string fg = dark ? "#E6E8EB" : "#1A1F26";
        string subFg = dark ? "#9AA2AE" : "#5C6470";
        string tabInactiveFg = dark ? "#D0D7DE" : "#475569";
        string accent = dark ? "#34BFF8" : "#2191EC";
        string accentText = dark ? "#34BFF8" : "#1B69A8";
        string primaryBg = "#1B69A8";
        string primaryHover = "#1768C2";
        string primaryPressed = "#145285";
        string readOnlyBg = dark ? "#2B313A" : "#F3F4F6";
        string disabledBg = dark ? "#2A3038" : "#E5E7EB";
        string tooltipBg = dark ? "#232830" : "#FFFFFF";

        return $@"<ResourceDictionary xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
                    xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">

    <Style TargetType=""Button"">
        <Setter Property=""Background"" Value=""{ctrlBg}""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""BorderBrush"" Value=""{ctrlBorder}""/>
        <Setter Property=""BorderThickness"" Value=""1""/>
        <Setter Property=""Padding"" Value=""10,4""/>
        <Setter Property=""SnapsToDevicePixels"" Value=""True""/>
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""Button"">
                    <Border x:Name=""Bd""
                            Background=""{{TemplateBinding Background}}""
                            BorderBrush=""{{TemplateBinding BorderBrush}}""
                            BorderThickness=""{{TemplateBinding BorderThickness}}""
                            CornerRadius=""0""
                            Padding=""{{TemplateBinding Padding}}""
                            SnapsToDevicePixels=""True"">
                        <ContentPresenter HorizontalAlignment=""{{TemplateBinding HorizontalContentAlignment}}""
                                          VerticalAlignment=""{{TemplateBinding VerticalContentAlignment}}""
                                          RecognizesAccessKey=""True""/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsDefault"" Value=""True"">
                            <Setter TargetName=""Bd"" Property=""CornerRadius"" Value=""3""/>
                            <Setter TargetName=""Bd"" Property=""BorderBrush"" Value=""#1668C4""/>
                            <Setter TargetName=""Bd"" Property=""Background"">
                                <Setter.Value>
                                    <LinearGradientBrush StartPoint=""0,0"" EndPoint=""0,1"">
                                        <GradientStop Color=""#1463BF"" Offset=""0""/>
                                        <GradientStop Color=""#1557AE"" Offset=""1""/>
                                    </LinearGradientBrush>
                                </Setter.Value>
                            </Setter>
                            <Setter Property=""Foreground"" Value=""#FFFFFF""/>
                            <Setter Property=""FontWeight"" Value=""Medium""/>
                        </Trigger>
                        <Trigger Property=""IsMouseOver"" Value=""True"">
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""{hover}""/>
                            <Setter TargetName=""Bd"" Property=""BorderBrush"" Value=""{ctrlBorder}""/>
                        </Trigger>
                        <MultiTrigger>
                            <MultiTrigger.Conditions>
                                <Condition Property=""IsDefault"" Value=""True""/>
                                <Condition Property=""IsMouseOver"" Value=""True""/>
                            </MultiTrigger.Conditions>
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""{primaryHover}""/>
                            <Setter TargetName=""Bd"" Property=""BorderBrush"" Value=""{accent}""/>
                        </MultiTrigger>
                        <Trigger Property=""IsPressed"" Value=""True"">
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""{pressed}""/>
                        </Trigger>
                        <MultiTrigger>
                            <MultiTrigger.Conditions>
                                <Condition Property=""IsDefault"" Value=""True""/>
                                <Condition Property=""IsPressed"" Value=""True""/>
                            </MultiTrigger.Conditions>
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""{primaryPressed}""/>
                        </MultiTrigger>
                        <Trigger Property=""IsEnabled"" Value=""False"">
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""{disabledBg}""/>
                            <Setter TargetName=""Bd"" Property=""BorderBrush"" Value=""{border}""/>
                            <Setter Property=""Foreground"" Value=""{subFg}""/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType=""TextBox"">
        <Setter Property=""Background"" Value=""{ctrlBg}""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""BorderBrush"" Value=""{ctrlBorder}""/>
        <Setter Property=""BorderThickness"" Value=""1""/>
        <Setter Property=""CaretBrush"" Value=""{fg}""/>
        <Setter Property=""SelectionBrush"" Value=""{primaryBg}""/>
        <Setter Property=""Padding"" Value=""5,3""/>
        <Style.Triggers>
            <Trigger Property=""IsReadOnly"" Value=""True"">
                <Setter Property=""Background"" Value=""{readOnlyBg}""/>
            </Trigger>
            <Trigger Property=""IsKeyboardFocused"" Value=""True"">
                <Setter Property=""BorderBrush"" Value=""{accent}""/>
            </Trigger>
            <Trigger Property=""IsEnabled"" Value=""False"">
                <Setter Property=""Foreground"" Value=""{subFg}""/>
            </Trigger>
        </Style.Triggers>
    </Style>

    <Style TargetType=""ComboBoxItem"">
        <Setter Property=""Background"" Value=""{ctrlBg}""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""Padding"" Value=""8,5""/>
        <Setter Property=""HorizontalContentAlignment"" Value=""Left""/>
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""ComboBoxItem"">
                    <Border x:Name=""Bd"" Background=""{{TemplateBinding Background}}"" Padding=""{{TemplateBinding Padding}}"">
                        <ContentPresenter/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsHighlighted"" Value=""True"">
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""{hover}""/>
                        </Trigger>
                        <Trigger Property=""IsSelected"" Value=""True"">
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""{pressed}""/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <ControlTemplate x:Key=""PpiepComboBoxTemplate"" TargetType=""ComboBox"">
        <Grid>
            <ToggleButton x:Name=""ToggleButton""
                          Focusable=""False""
                          ClickMode=""Press""
                          IsChecked=""{{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={{RelativeSource TemplatedParent}}}}"">
                <ToggleButton.Template>
                    <ControlTemplate TargetType=""ToggleButton"">
                        <Border x:Name=""Bd"" Background=""{ctrlBg}"" BorderBrush=""{ctrlBorder}"" BorderThickness=""1"" CornerRadius=""3"">
                            <Grid>
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width=""*""/>
                                    <ColumnDefinition Width=""22""/>
                                </Grid.ColumnDefinitions>
                                <Path Grid.Column=""1"" HorizontalAlignment=""Center"" VerticalAlignment=""Center""
                                      Fill=""{fg}"" Data=""M 0,0 L 4,4 L 8,0 Z""/>
                            </Grid>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property=""IsMouseOver"" Value=""True"">
                                <Setter TargetName=""Bd"" Property=""BorderBrush"" Value=""{accent}""/>
                                <Setter TargetName=""Bd"" Property=""Background"" Value=""{hover}""/>
                            </Trigger>
                            <Trigger Property=""IsChecked"" Value=""True"">
                                <Setter TargetName=""Bd"" Property=""BorderBrush"" Value=""{accent}""/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </ToggleButton.Template>
            </ToggleButton>
            <ContentPresenter x:Name=""ContentSite""
                              IsHitTestVisible=""False""
                              TextElement.Foreground=""{{TemplateBinding Foreground}}""
                              Content=""{{TemplateBinding SelectionBoxItem}}""
                              ContentTemplate=""{{TemplateBinding SelectionBoxItemTemplate}}""
                              ContentTemplateSelector=""{{TemplateBinding ItemTemplateSelector}}""
                              Margin=""7,3,26,3""
                              VerticalAlignment=""Center""
                              HorizontalAlignment=""Left""/>
            <Popup x:Name=""PART_Popup""
                   Placement=""Bottom""
                   IsOpen=""{{TemplateBinding IsDropDownOpen}}""
                   AllowsTransparency=""True""
                   Focusable=""False""
                   PopupAnimation=""Fade"">
                <Grid MinWidth=""{{TemplateBinding ActualWidth}}"" MaxHeight=""{{TemplateBinding MaxDropDownHeight}}"">
                    <Border Background=""{bg}"" BorderBrush=""{accent}"" BorderThickness=""1"" CornerRadius=""3"">
                        <ScrollViewer SnapsToDevicePixels=""True"">
                            <ItemsPresenter KeyboardNavigation.DirectionalNavigation=""Contained""/>
                        </ScrollViewer>
                    </Border>
                </Grid>
            </Popup>
        </Grid>
    </ControlTemplate>

    <Style TargetType=""ComboBox"">
        <Setter Property=""Background"" Value=""{ctrlBg}""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""BorderBrush"" Value=""{ctrlBorder}""/>
        <Setter Property=""BorderThickness"" Value=""1""/>
        <Setter Property=""Padding"" Value=""6,3""/>
        <Setter Property=""SnapsToDevicePixels"" Value=""True""/>
        <Setter Property=""Template"" Value=""{{StaticResource PpiepComboBoxTemplate}}""/>
    </Style>

    <Style TargetType=""CheckBox"">
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""Background"" Value=""{ctrlBg}""/>
        <Setter Property=""BorderBrush"" Value=""{ctrlBorder}""/>
        <Setter Property=""VerticalContentAlignment"" Value=""Center""/>
        <Setter Property=""SnapsToDevicePixels"" Value=""True""/>
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""CheckBox"">
                    <Grid Background=""Transparent"" SnapsToDevicePixels=""True"">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width=""Auto""/>
                            <ColumnDefinition Width=""*""/>
                        </Grid.ColumnDefinitions>
                        <Border x:Name=""CheckBoxBorder""
                                Grid.Column=""0""
                                Width=""15"" Height=""15""
                                CornerRadius=""2""
                                Background=""{ctrlBg}""
                                BorderBrush=""{ctrlBorder}""
                                BorderThickness=""1""
                                VerticalAlignment=""Center""
                                Margin=""0,0,6,0"">
                            <Grid>
                                <Path x:Name=""CheckMark""
                                      Data=""M 2.5,6.5 L 5.5,9.5 L 11,3.5""
                                      Stroke=""#FFFFFF""
                                      StrokeThickness=""2""
                                      StrokeStartLineCap=""Round""
                                      StrokeEndLineCap=""Round""
                                      StrokeLineJoin=""Round""
                                      Visibility=""Collapsed""/>
                                <Rectangle x:Name=""IndeterminateMark""
                                           Width=""8"" Height=""2""
                                           Fill=""#FFFFFF""
                                           HorizontalAlignment=""Center""
                                           VerticalAlignment=""Center""
                                           Visibility=""Collapsed""/>
                            </Grid>
                        </Border>
                        <ContentPresenter Grid.Column=""1""
                                          HorizontalAlignment=""{{TemplateBinding HorizontalContentAlignment}}""
                                          VerticalAlignment=""{{TemplateBinding VerticalContentAlignment}}""
                                          RecognizesAccessKey=""True""/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsMouseOver"" Value=""True"">
                            <Setter TargetName=""CheckBoxBorder"" Property=""BorderBrush"" Value=""{accent}""/>
                        </Trigger>
                        <Trigger Property=""IsChecked"" Value=""True"">
                            <Setter TargetName=""CheckBoxBorder"" Property=""Background"" Value=""#1B69A8""/>
                            <Setter TargetName=""CheckBoxBorder"" Property=""BorderBrush"" Value=""{accent}""/>
                            <Setter TargetName=""CheckMark"" Property=""Visibility"" Value=""Visible""/>
                        </Trigger>
                        <Trigger Property=""IsChecked"" Value=""{{x:Null}}"">
                            <Setter TargetName=""CheckBoxBorder"" Property=""Background"" Value=""#1B69A8""/>
                            <Setter TargetName=""CheckBoxBorder"" Property=""BorderBrush"" Value=""{accent}""/>
                            <Setter TargetName=""IndeterminateMark"" Property=""Visibility"" Value=""Visible""/>
                        </Trigger>
                        <Trigger Property=""IsEnabled"" Value=""False"">
                            <Setter Property=""Opacity"" Value=""0.45""/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType=""RadioButton"">
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""Background"" Value=""{ctrlBg}""/>
        <Setter Property=""BorderBrush"" Value=""{ctrlBorder}""/>
        <Setter Property=""VerticalContentAlignment"" Value=""Center""/>
        <Setter Property=""SnapsToDevicePixels"" Value=""True""/>
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""RadioButton"">
                    <Grid Background=""Transparent"" SnapsToDevicePixels=""True"">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width=""Auto""/>
                            <ColumnDefinition Width=""*""/>
                        </Grid.ColumnDefinitions>
                        <Grid Grid.Column=""0"" Width=""15"" Height=""15"" VerticalAlignment=""Center"" Margin=""0,0,6,0"">
                            <Ellipse x:Name=""RadioOuter""
                                     Fill=""{ctrlBg}""
                                     Stroke=""{ctrlBorder}""
                                     StrokeThickness=""1.2""/>
                            <Ellipse x:Name=""RadioDot""
                                     Width=""7"" Height=""7""
                                     Fill=""{accentText}""
                                     HorizontalAlignment=""Center""
                                     VerticalAlignment=""Center""
                                     Visibility=""Collapsed""/>
                        </Grid>
                        <ContentPresenter Grid.Column=""1""
                                          HorizontalAlignment=""{{TemplateBinding HorizontalContentAlignment}}""
                                          VerticalAlignment=""{{TemplateBinding VerticalContentAlignment}}""
                                          RecognizesAccessKey=""True""/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsMouseOver"" Value=""True"">
                            <Setter TargetName=""RadioOuter"" Property=""Stroke"" Value=""{accent}""/>
                        </Trigger>
                        <Trigger Property=""IsChecked"" Value=""True"">
                            <Setter TargetName=""RadioOuter"" Property=""Stroke"" Value=""{accent}""/>
                            <Setter TargetName=""RadioDot"" Property=""Visibility"" Value=""Visible""/>
                        </Trigger>
                        <Trigger Property=""IsEnabled"" Value=""False"">
                            <Setter Property=""Opacity"" Value=""0.45""/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType=""TabControl"">
        <Setter Property=""Background"" Value=""{ctrlBg}""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""BorderBrush"" Value=""{border}""/>
        <Setter Property=""BorderThickness"" Value=""1""/>
        <Setter Property=""Padding"" Value=""4""/>
    </Style>

    <Style TargetType=""TabItem"">
        <Setter Property=""Foreground"" Value=""{tabInactiveFg}""/>
        <Setter Property=""Background"" Value=""{bg}""/>
        <Setter Property=""Padding"" Value=""12,6""/>
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""TabItem"">
                    <Border x:Name=""Bd""
                            Background=""{bg}""
                            BorderBrush=""{border}""
                            BorderThickness=""1,1,1,0""
                            CornerRadius=""3,3,0,0""
                            Padding=""{{TemplateBinding Padding}}""
                            Margin=""0,0,2,0"">
                        <ContentPresenter ContentSource=""Header""
                                          HorizontalAlignment=""Center""
                                          VerticalAlignment=""Center""/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsMouseOver"" Value=""True"">
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""{hover}""/>
                            <Setter Property=""Foreground"" Value=""{fg}""/>
                        </Trigger>
                        <Trigger Property=""IsSelected"" Value=""True"">
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""{pressed}""/>
                            <Setter TargetName=""Bd"" Property=""BorderBrush"" Value=""{accent}""/>
                            <Setter Property=""Foreground"" Value=""{accentText}""/>
                            <Setter Property=""FontWeight"" Value=""SemiBold""/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType=""DataGrid"">
        <Setter Property=""Background"" Value=""{bg}""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""RowBackground"" Value=""{bg}""/>
        <Setter Property=""AlternatingRowBackground"" Value=""{ctrlBg}""/>
        <Setter Property=""AlternationCount"" Value=""2""/>
        <Setter Property=""BorderBrush"" Value=""{border}""/>
        <Setter Property=""HorizontalGridLinesBrush"" Value=""{border}""/>
        <Setter Property=""VerticalGridLinesBrush"" Value=""{border}""/>
    </Style>

    <Style TargetType=""DataGridColumnHeader"">
        <Setter Property=""Background"" Value=""{headerBg}""/>
        <Setter Property=""Foreground"" Value=""{tabInactiveFg}""/>
        <Setter Property=""BorderBrush"" Value=""{border}""/>
        <Setter Property=""BorderThickness"" Value=""0,0,1,1""/>
        <Setter Property=""Padding"" Value=""8,6""/>
        <Setter Property=""FontWeight"" Value=""SemiBold""/>
        <Setter Property=""HorizontalContentAlignment"" Value=""Center""/>
        <Setter Property=""VerticalContentAlignment"" Value=""Center""/>
    </Style>

    <Style TargetType=""DataGridRow"">
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Style.Triggers>
            <Trigger Property=""IsMouseOver"" Value=""True"">
                <Setter Property=""Background"" Value=""{hover}""/>
            </Trigger>
            <Trigger Property=""IsSelected"" Value=""True"">
                <Setter Property=""Background"" Value=""{pressed}""/>
                <Setter Property=""Foreground"" Value=""{fg}""/>
            </Trigger>
        </Style.Triggers>
    </Style>

    <Style TargetType=""DataGridCell"">
        <Setter Property=""BorderThickness"" Value=""0""/>
        <Setter Property=""Padding"" Value=""6,4""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""HorizontalContentAlignment"" Value=""Center""/>
        <Setter Property=""VerticalContentAlignment"" Value=""Center""/>
        <Setter Property=""TextBlock.TextAlignment"" Value=""Center""/>
        <Style.Triggers>
            <Trigger Property=""IsSelected"" Value=""True"">
                <Setter Property=""Background"" Value=""{pressed}""/>
                <Setter Property=""Foreground"" Value=""{fg}""/>
            </Trigger>
        </Style.Triggers>
    </Style>

    <Style TargetType=""Expander"">
        <Setter Property=""Background"" Value=""{cardBg}""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""BorderBrush"" Value=""{border}""/>
        <Setter Property=""BorderThickness"" Value=""1""/>
        <Setter Property=""Padding"" Value=""6,4""/>
    </Style>

    <Style TargetType=""ToolTip"">
        <Setter Property=""Background"" Value=""{tooltipBg}""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""BorderBrush"" Value=""{accent}""/>
        <Setter Property=""BorderThickness"" Value=""1""/>
        <Setter Property=""Padding"" Value=""8,5""/>
    </Style>

    <Style TargetType=""ListBox"">
        <Setter Property=""Background"" Value=""{ctrlBg}""/>
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""BorderBrush"" Value=""{border}""/>
    </Style>

    <Style TargetType=""ListBoxItem"">
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Style.Triggers>
            <Trigger Property=""IsMouseOver"" Value=""True"">
                <Setter Property=""Background"" Value=""{hover}""/>
            </Trigger>
            <Trigger Property=""IsSelected"" Value=""True"">
                <Setter Property=""Background"" Value=""{pressed}""/>
            </Trigger>
        </Style.Triggers>
    </Style>

    <Style TargetType=""GroupBox"">
        <Setter Property=""Foreground"" Value=""{fg}""/>
        <Setter Property=""BorderBrush"" Value=""{border}""/>
    </Style>
</ResourceDictionary>";
    }

    private static readonly HashSet<uint> LightBgColors = new()
    {
        0xF4F6F8, 0xF7F7F7, 0xFFFFFF, 0xF2F2F2, 0xE8EDF3, 0xEAEFF5,
        0xFAFAFA, 0xF5F7FA, 0xF8FAFC, 0xF1F5F9, 0xEFF6FF, 0xE5E7EB, 0xEFEFEF
    };

    private static readonly HashSet<uint> LightBorderColors = new()
    {
        0xD8DDE3, 0xCCCCCC, 0xDDDDDD, 0xE2E6EC, 0xCBD5E1, 0x94A3B8, 0xE5E7EB
    };

    private static readonly HashSet<uint> DarkTextColors = new()
    {
        0x1F2328, 0x000000, 0x222222, 0x333333, 0x444444, 0x555555, 0x5C6670, 0x666666,
        0x111827, 0x1F2937, 0x374151, 0x4A5568, 0x1E293B, 0x0F172A, 0x334155, 0x475569
    };

    private static readonly HashSet<uint> AccentLinkTextColors = new()
    {
        0x1B69A8, 0x1D4ED8, 0x2B6BE6, 0x0369A1
    };

    private static uint RgbKey(Color color) => ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

        public static void AttachWindow(Window? window)
    {
        if (window == null) return;
        try
        {
            bool dark = ResolveHostIsDark();
            var attached = new AttachedWindowTheme(window, dark);
            lock (AttachedWindows)
            {
                AttachedWindows.RemoveAll(item => !item.Window.TryGetTarget(out _));
                if (AttachedWindows.Exists(item => item.Window.TryGetTarget(out var tracked) && ReferenceEquals(tracked, window)))
                    return;
                AttachedWindows.Add(attached);
            }
            window.Closed += (_, _) =>
            {
                lock (AttachedWindows) AttachedWindows.Remove(attached);
            };

            var colors = Apply(window, dark);
            UpdateWindowStyles(window, attached);
            try
            {
                string key = ResolveWindowKey(window);
                if (WindowPlacementStore.TryGet(key)?.IsPinned == true)
                    SetIsPinned(window, true);
            }
            catch { }
            AttachFramelessChrome(window, colors, dark, attached);
            ApplyCompactWindowSize(window);
            AttachPlacementPersistence(window);
            AttachHoverOpacity(window);
            window.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape && !e.Handled)
                {
                    e.Handled = true;
                    TrySafeClose(window);
                }
            };

            RoutedEventHandler? onLoaded = null;
            onLoaded = (_, _) =>
            {
                window.Loaded -= onLoaded;
                try
                {
                    if (attached.Dark) ApplyVisualTree(window, Dark, dark: true);
                    ApplyCenterAlignmentToDataGrids(window);
                    PolishResultBoxes(window);
                }
                catch { }
            };
            window.Loaded += onLoaded;
        }
        catch { }
    }

    public static void ApplyToAttachedWindows(bool dark)
    {
        AttachedWindowTheme[] attachedWindows;
        lock (AttachedWindows)
        {
            AttachedWindows.RemoveAll(item => !item.Window.TryGetTarget(out _));
            attachedWindows = AttachedWindows.ToArray();
        }

        foreach (var attached in attachedWindows)
        {
            if (!attached.Window.TryGetTarget(out var window) || window.Dispatcher.HasShutdownStarted)
                continue;

            window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (attached.Dark == dark || !window.IsLoaded) return;
                attached.Dark = dark;
                Apply(window, dark);
                UpdateWindowStyles(window, attached);
                attached.RefreshPinVisual?.Invoke(dark);
            }));
        }
    }

    private static void UpdateWindowStyles(Window window, AttachedWindowTheme attached)
    {
        try
        {
            if (XamlReader.Parse(BuildImplicitStylesXaml(attached.Dark)) is not ResourceDictionary styles)
                return;

            var dictionaries = window.Resources.MergedDictionaries;
            int index = attached.Styles != null ? dictionaries.IndexOf(attached.Styles) : -1;
            if (index >= 0) dictionaries[index] = styles;
            else dictionaries.Add(styles);
            attached.Styles = styles;
        }
        catch {  }
    }

        public static void AttachFramelessChrome(Window window, HostColors c, bool dark)
        => AttachFramelessChrome(window, c, dark, null);

    private static void AttachFramelessChrome(Window window, HostColors c, bool dark, AttachedWindowTheme? attached)
    {
        if (window == null) return;
        if (window.WindowStyle == WindowStyle.None || WindowChrome.GetWindowChrome(window) != null)
            return;
        if (window.Content is not UIElement inner)
            return;
        if (inner is FrameworkElement fe && Equals(fe.Tag, "PpiepChromeRoot"))
            return;

        window.WindowStyle = WindowStyle.None;
        var chrome = new WindowChrome
        {
            CaptionHeight = 36,
            CornerRadius = new CornerRadius(0),
            GlassFrameThickness = new Thickness(0),
            ResizeBorderThickness = window.ResizeMode == ResizeMode.NoResize ? new Thickness(0) : new Thickness(6),
            UseAeroCaptionButtons = false,
        };
        WindowChrome.SetWindowChrome(window, chrome);

        window.Content = null;

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(window.Title) ? "빠이프 (PPiep)" : window.Title,
            Foreground = dark ? Brush("#D0D7DE") : c.TextBrush,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 8, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(titleText, 0);
        headerGrid.Children.Add(titleText);

        var pinImage = new Image
        {
            Width = 14,
            Height = 14,
            SnapsToDevicePixels = true,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(pinImage, BitmapScalingMode.HighQuality);

        var pinBtn = new Button
        {
            Content = pinImage,
            Tag = "PpiepPinButton",
            Width = 26,
            Height = 22,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };
        WindowChrome.SetIsHitTestVisibleInChrome(pinBtn, true);

        bool currentDark = dark;
        void UpdatePinVisual(bool isDark)
        {
            currentDark = isDark;
            bool pinned = GetIsPinned(window);
            pinImage.Source = FeatureIcons.GetSmall(pinned ? "pin_on" : "pin_off", isDark);
            if (pinned)
            {
                pinBtn.Background = isDark ? Brush("#1E3A5F") : Brush("#DBEAFE");
                pinBtn.BorderBrush = isDark ? Brush("#34BFF8") : Brush("#1B69A8");
                pinBtn.ToolTip = "창 고정됨 (클릭하여 해제)";
            }
            else
            {
                pinBtn.Background = Brushes.Transparent;
                pinBtn.BorderBrush = Brushes.Transparent;
                pinBtn.ToolTip = "창 고정 (켜면 다른 기능을 열어도 닫히지 않고 항상 선명하게 유지)";
            }
        }

        UpdatePinVisual(dark);
        if (attached != null) attached.RefreshPinVisual = UpdatePinVisual;

        pinBtn.Click += (_, _) =>
        {
            bool next = !GetIsPinned(window);
            SetIsPinned(window, next);
            try { WindowPlacementStore.SetPinned(ResolveWindowKey(window), next); }
            catch { }
            UpdatePinVisual(currentDark);
        };
        Grid.SetColumn(pinBtn, 1);
        headerGrid.Children.Add(pinBtn);

        var escBtn = new Button
        {
            Content = "ESC",
            Tag = "PpiepChromeButton",
            Height = 22,
            Padding = new Thickness(7, 0, 7, 0),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Background = dark ? Brush("#384049") : Brush("#FFFFFF"),
            Foreground = dark ? Brush("#D0D7DE") : c.TextBrush,
            BorderBrush = dark ? Brush("#515D66") : c.BorderBrush,
            BorderThickness = new Thickness(1),
            ToolTip = "닫기 (Esc)",
            Cursor = Cursors.Hand,
        };
        WindowChrome.SetIsHitTestVisibleInChrome(escBtn, true);
        escBtn.Click += (_, _) => TrySafeClose(window);
        Grid.SetColumn(escBtn, 2);
        headerGrid.Children.Add(escBtn);

        var closeBtn = new Button
        {
            Content = "✕",
            Tag = "PpiepChromeButton",
            Width = 30,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Background = Brushes.Transparent,
            Foreground = dark ? Brush("#D0D7DE") : c.TextBrush,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ToolTip = "창 닫기 (Esc)",
            Cursor = Cursors.Hand,
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        closeBtn.Click += (_, _) => TrySafeClose(window);
        Grid.SetColumn(closeBtn, 3);
        headerGrid.Children.Add(closeBtn);

        var headerBar = new Border
        {
            Tag = "PpiepChromeHeader",
            Background = Brush(c.HeaderBar),
            BorderBrush = c.BorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerGrid,
        };
        Grid.SetRow(headerBar, 0);
        layout.Children.Add(headerBar);

        Grid.SetRow(inner, 1);
        layout.Children.Add(inner);

        var outerFrame = new Border
        {
            Tag = "PpiepChromeRoot",
            Background = c.BgBrush,
            BorderBrush = dark ? Brush("#46566B") : c.BorderBrush,
            BorderThickness = new Thickness(1),
            Child = layout,
        };
        if (window.Resources.Contains("Host.Bg"))
        {
            titleText.SetResourceReference(TextBlock.ForegroundProperty, "Host.Text");
            escBtn.SetResourceReference(Control.BackgroundProperty, "Host.Card");
            escBtn.SetResourceReference(Control.ForegroundProperty, "Host.Text");
            escBtn.SetResourceReference(Control.BorderBrushProperty, "Host.Border");
            closeBtn.SetResourceReference(Control.ForegroundProperty, "Host.Text");
            headerBar.SetResourceReference(Border.BackgroundProperty, "Host.HeaderBar");
            headerBar.SetResourceReference(Border.BorderBrushProperty, "Host.Border");
            outerFrame.SetResourceReference(Border.BackgroundProperty, "Host.Bg");
            outerFrame.SetResourceReference(Border.BorderBrushProperty, "Host.Border");
        }
        window.Content = outerFrame;
    }

    private const double CompactLinearScale = 0.70710678;
    private const double HoverOpaqueOpacity = 1.0;
    private const double OutsideTranslucentOpacity = 0.5;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

        public static void ApplyCompactWindowSize(Window? window)
    {
        if (window == null) return;
        try
        {
            if (!double.IsNaN(window.Width) && window.Width >= 460.0)
            {
                double targetW = Math.Max(360.0, Math.Round(window.Width * CompactLinearScale));
                if (window.MinWidth > targetW)
                    window.MinWidth = Math.Max(340.0, Math.Round(targetW * 0.85));
                window.Width = targetW;
            }
            if (!double.IsNaN(window.Height) && window.Height >= 340.0 && window.SizeToContent != SizeToContent.Height)
            {
                double targetH = Math.Max(260.0, Math.Round(window.Height * CompactLinearScale));
                if (window.MinHeight > targetH)
                    window.MinHeight = Math.Max(240.0, Math.Round(targetH * 0.85));
                window.Height = targetH;
            }
        }
        catch { }
    }

        public static string ResolveWindowKey(Window? window)
    {
        if (window == null) return string.Empty;
        try
        {
            string? autoId = AutomationProperties.GetAutomationId(window);
            if (!string.IsNullOrWhiteSpace(autoId)) return autoId!.Trim();
        }
        catch { }
        return window.GetType().Name;
    }

        public static void AttachPlacementPersistence(Window? window)
    {
        if (window == null) return;
        try
        {
            if (window.SizeToContent == SizeToContent.WidthAndHeight) return;
            if (!double.IsNaN(window.Width) && window.Width < 340.0) return;

            string windowKey = ResolveWindowKey(window);
            if (string.IsNullOrWhiteSpace(windowKey)) return;

            var existing = WindowPlacementStore.TryGet(windowKey);
            if (existing != null && existing.HasValidBounds)
            {
                (double vLeft, double vTop, double vWidth, double vHeight) = GetVirtualWorkArea();
                var clamped = WindowPlacementStore.ClampToWorkArea(
                    existing.Left, existing.Top, existing.Width, existing.Height,
                    vLeft, vTop, vWidth, vHeight);

                window.WindowStartupLocation = WindowStartupLocation.Manual;
                if (window.MinWidth > clamped.Width)
                    window.MinWidth = Math.Max(200.0, clamped.Width);
                if (window.MinHeight > clamped.Height)
                    window.MinHeight = Math.Max(160.0, clamped.Height);
                window.Left = clamped.Left;
                window.Top = clamped.Top;
                window.Width = clamped.Width;
                window.Height = clamped.Height;
            }

            var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };

            void SaveCurrent(bool recordTelemetry, string trigger)
            {
                try
                {
                    if (!TryCaptureSafeBounds(window, out double left, out double top, out double width, out double height))
                        return;

                    (double sLeft, double sTop, double sWidth, double sHeight, string monitorRole) = GetMonitorMetrics(left, top);
                    double dpi = ResolveDpiScale(window);
                    bool pinned = GetIsPinned(window);

                    WindowPlacementStore.SavePlacement(
                        windowKey, left, top, width, height,
                        sLeft, sTop, sWidth, sHeight, dpi, isPinned: pinned);

                    if (recordTelemetry)
                    {
                        WindowPlacementStore.RecordTelemetry(
                            windowKey, left, top, width, height,
                            sLeft, sTop, sWidth, sHeight, dpi, pinned,
                            trigger: trigger, monitorRole: monitorRole);
                    }
                }
                catch { }
            }

            debounce.Tick += (_, _) =>
            {
                debounce.Stop();
                SaveCurrent(recordTelemetry: false, trigger: "move_resize");
            };

            void ScheduleSave()
            {
                if (!window.IsLoaded) return;
                debounce.Stop();
                debounce.Start();
            }

            window.LocationChanged += (_, _) => ScheduleSave();
            window.SizeChanged += (_, _) => ScheduleSave();
            window.Closing += (_, _) =>
            {
                debounce.Stop();
                SaveCurrent(recordTelemetry: true, trigger: "close");
            };
        }
        catch { }
    }

    private static bool TryCaptureSafeBounds(Window window, out double left, out double top, out double width, out double height)
    {
        left = top = width = height = 0.0;
        if (window.WindowState == WindowState.Normal)
        {
            left = window.Left;
            top = window.Top;
            width = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
            height = window.ActualHeight > 0 ? window.ActualHeight : window.Height;
        }
        else
        {
            Rect rb = window.RestoreBounds;
            if (rb.IsEmpty) return false;
            left = rb.Left;
            top = rb.Top;
            width = rb.Width;
            height = rb.Height;
        }

        if (double.IsNaN(left) || double.IsInfinity(left)
            || double.IsNaN(top) || double.IsInfinity(top)
            || double.IsNaN(width) || double.IsInfinity(width)
            || double.IsNaN(height) || double.IsInfinity(height))
            return false;

        if (left <= -10000.0 || top <= -10000.0) return false;
        if (width < 200.0 || height < 160.0) return false;
        return true;
    }

    private static (double Left, double Top, double Width, double Height) GetVirtualWorkArea()
    {
        double vw = SystemParameters.VirtualScreenWidth;
        double vh = SystemParameters.VirtualScreenHeight;
        if (vw > 100.0 && vh > 100.0)
            return (SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, vw, vh);
        Rect wa = SystemParameters.WorkArea;
        if (wa.Width > 100.0 && wa.Height > 100.0)
            return (wa.Left, wa.Top, wa.Width, wa.Height);
        return (0.0, 0.0, 1920.0, 1080.0);
    }

    private static (double Left, double Top, double Width, double Height, string MonitorRole) GetMonitorMetrics(double left, double top)
    {
        Rect primary = SystemParameters.WorkArea;
        double pw = primary.Width > 100.0 ? primary.Width : SystemParameters.PrimaryScreenWidth;
        double ph = primary.Height > 100.0 ? primary.Height : SystemParameters.PrimaryScreenHeight;
        if (pw <= 100.0) pw = 1920.0;
        if (ph <= 100.0) ph = 1080.0;

        bool onPrimary = left >= primary.Left - 50 && left < primary.Right + 50
                         && top >= primary.Top - 50 && top < primary.Bottom + 50;
        if (onPrimary)
            return (primary.Left, primary.Top, pw, ph, "primary");

        return (SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            Math.Max(pw, SystemParameters.VirtualScreenWidth),
            Math.Max(ph, SystemParameters.VirtualScreenHeight), "secondary");
    }

    private static double ResolveDpiScale(Window window)
    {
        try
        {
            var src = PresentationSource.FromVisual(window);
            if (src?.CompositionTarget != null)
            {
                double m11 = src.CompositionTarget.TransformToDevice.M11;
                if (m11 > 0.1 && !double.IsNaN(m11)) return m11;
            }
        }
        catch { }
        return 1.0;
    }

        public static void AttachHoverOpacity(Window? window)
    {
        if (window == null || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        try
        {
            if (window.WindowStyle == WindowStyle.None
                && !window.AllowsTransparency
                && new WindowInteropHelper(window).Handle == IntPtr.Zero)
            {
                window.AllowsTransparency = true;
            }
            if (!window.AllowsTransparency) return;

            IntPtr hwnd = IntPtr.Zero;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };

            bool IsCursorOnWindowOrCapture()
            {
                if (hwnd == IntPtr.Zero) return true;
                if (GetIsPinned(window)) return true;
                if (GetCursorPos(out NativePoint pt) && GetWindowRect(hwnd, out NativeRect rc))
                {
                    if (pt.X >= rc.Left && pt.X <= rc.Right && pt.Y >= rc.Top && pt.Y <= rc.Bottom)
                        return true;
                }
                if (Mouse.Captured is DependencyObject cap && ReferenceEquals(Window.GetWindow(cap), window))
                    return true;
                if (HasOpenDropDownOrPopup(window))
                    return true;
                if (HasVisibleModalChildPopup(hwnd))
                    return true;
                return false;
            }

            void UpdateOpacity(bool forceOpaque = false)
            {
                if (hwnd == IntPtr.Zero || !window.IsVisible) return;
                double target = (forceOpaque || IsCursorOnWindowOrCapture())
                    ? HoverOpaqueOpacity
                    : OutsideTranslucentOpacity;
                if (Math.Abs(window.Opacity - target) > 0.01)
                    window.Opacity = target;
            }

            void StartTracking()
            {
                if (hwnd == IntPtr.Zero)
                {
                    hwnd = new WindowInteropHelper(window).Handle;
                    if (hwnd == IntPtr.Zero) return;
                    timer.Start();
                }
                UpdateOpacity();
            }

            timer.Tick += (_, _) => UpdateOpacity();
            window.SourceInitialized += (_, _) => StartTracking();
            window.Loaded += (_, _) => StartTracking();
            window.ContentRendered += (_, _) => StartTracking();
            window.MouseEnter += (_, _) => UpdateOpacity(forceOpaque: true);
            window.MouseLeave += (_, _) => UpdateOpacity();
            window.Closed += (_, _) =>
            {
                timer.Stop();
                hwnd = IntPtr.Zero;
            };

            if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
                StartTracking();
        }
        catch { }
    }

    private static bool HasVisibleModalChildPopup(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            IntPtr popup = GetLastActivePopup(hwnd);
            return popup != IntPtr.Zero && popup != hwnd && IsWindowVisible(popup);
        }
        catch { return false; }
    }

    private static bool HasOpenDropDownOrPopup(DependencyObject root)
    {
        if (root == null) return false;
        try
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is ComboBox cb && cb.IsDropDownOpen) return true;
                if (child is Popup pop && pop.IsOpen) return true;
                if (HasOpenDropDownOrPopup(child)) return true;
            }
        }
        catch { }
        return false;
    }

    private static void TrySafeClose(Window window)
    {
        try
        {
            if (window.IsVisible) window.Close();
        }
        catch { }
    }

    private static readonly DependencyProperty DataGridCenterAttachedProperty =
        DependencyProperty.RegisterAttached("DataGridCenterAttached", typeof(bool), typeof(HostTheme), new PropertyMetadata(false));

    internal static void ApplyCenterAlignmentToDataGrids(DependencyObject root)
    {
        if (root == null) return;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is DataGrid dg)
            {
                EnsureDataGridCentered(dg);
            }
            ApplyCenterAlignmentToDataGrids(child);
        }
    }

    private static void EnsureDataGridCentered(DataGrid dg)
    {
        foreach (var col in dg.Columns)
            ApplyCenterToColumn(col);

        if ((bool)dg.GetValue(DataGridCenterAttachedProperty)) return;
        dg.SetValue(DataGridCenterAttachedProperty, true);

        dg.AutoGeneratingColumn += (_, e) => ApplyCenterToColumn(e.Column);
        dg.Columns.CollectionChanged += (_, e) =>
        {
            if (e.NewItems == null) return;
            foreach (var item in e.NewItems)
            {
                if (item is DataGridColumn col) ApplyCenterToColumn(col);
            }
        };
    }

    private static void ApplyCenterToColumn(DataGridColumn? col)
    {
        if (col is not DataGridTextColumn textCol) return;
        try
        {
            var style = new Style(typeof(TextBlock), textCol.ElementStyle);
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
            style.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center));
            style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
            textCol.ElementStyle = style;
        }
        catch { }
    }

    internal static void PolishResultBoxes(DependencyObject root)
    {
        if (root == null) return;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox tb
                && tb.IsReadOnly
                && tb.Name is "ResultBox" or "ReportText" or "PlanText" or "DiagText")
            {
                tb.Padding = new Thickness(10, 8, 10, 8);
                if (string.IsNullOrWhiteSpace(tb.Text))
                    tb.Text = "설정을 확인한 뒤 하단 실행 버튼을 누르면 검토 결과가 여기에 표시됩니다.";
            }
            PolishResultBoxes(child);
        }
    }

    internal static void ApplyVisualTree(DependencyObject root, HostColors c, bool dark)
    {
        if (root == null || !dark) return;
        if (root is EngineeringPreviewCanvas) return;
        if (root is FrameworkElement rootFe && (Equals(rootFe.Tag, "PpiepChromeHeader") || Equals(rootFe.Tag, "PreserveLightPaper"))) return;

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is EngineeringPreviewCanvas) continue;
            if (child is FrameworkElement childFe && (Equals(childFe.Tag, "PpiepChromeHeader") || Equals(childFe.Tag, "PreserveLightPaper"))) continue;

            switch (child)
            {
                case Button btn:
                    if (!btn.IsDefault && btn.Background is SolidColorBrush bsb)
                    {
                        uint rgb = RgbKey(bsb.Color);
                        if (LightBgColors.Contains(rgb))
                        {
                            btn.Background = Brush("#384049");
                            btn.Foreground = c.TextBrush;
                        }
                    }
                    if (!btn.IsDefault && btn.BorderBrush is SolidColorBrush bbr && LightBorderColors.Contains(RgbKey(bbr.Color)))
                        btn.BorderBrush = Brush("#515D66");
                    break;
                case Border border:
                    if (border.Background is SolidColorBrush bgb && bgb.Color.A > 0 && LightBgColors.Contains(RgbKey(bgb.Color)))
                        border.Background = RgbKey(bgb.Color) == 0xFFFFFF ? c.CardBrush : c.BgBrush;
                    if (border.BorderBrush is SolidColorBrush brb && LightBorderColors.Contains(RgbKey(brb.Color)))
                        border.BorderBrush = c.BorderBrush;
                    break;
                case TextBlock tb:
                    if (tb.Foreground is SolidColorBrush tfb)
                    {
                        uint rgb = RgbKey(tfb.Color);
                        if (AccentLinkTextColors.Contains(rgb))
                            tb.SetResourceReference(TextBlock.ForegroundProperty, "Host.AccentText");
                        else if (DarkTextColors.Contains(rgb))
                            tb.Foreground = rgb is 0x555555 or 0x5C6670 or 0x666666 ? c.SubTextBrush : c.TextBrush;
                    }
                    break;
                case Panel panel:
                    if (panel.Background is SolidColorBrush pbg && pbg.Color.A > 0 && LightBgColors.Contains(RgbKey(pbg.Color)))
                        panel.Background = RgbKey(pbg.Color) == 0xFFFFFF ? c.CardBrush : c.BgBrush;
                    break;
                case Control ctl:
                    if (ctl.Background is SolidColorBrush cbg && cbg.Color.A > 0 && LightBgColors.Contains(RgbKey(cbg.Color)))
                        ctl.Background = RgbKey(cbg.Color) == 0xFFFFFF ? Brush("#384049") : c.BgBrush;
                    if (ctl.Foreground is SolidColorBrush cfg && DarkTextColors.Contains(RgbKey(cfg.Color)))
                        ctl.Foreground = c.TextBrush;
                    if (ctl.BorderBrush is SolidColorBrush cbr && LightBorderColors.Contains(RgbKey(cbr.Color)))
                        ctl.BorderBrush = c.BorderBrush;
                    if (ctl is DataGrid dg)
                    {
                        dg.RowBackground = c.BgBrush;
                        dg.AlternatingRowBackground = Brush("#384049");
                        dg.HorizontalGridLinesBrush = c.BorderBrush;
                        dg.VerticalGridLinesBrush = c.BorderBrush;
                    }
                    break;
            }
            ApplyVisualTree(child, c, dark);
        }
    }
}
