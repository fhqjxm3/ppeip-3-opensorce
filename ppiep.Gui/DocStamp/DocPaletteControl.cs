using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DocStamp.Core;
using ppiep.Gui;

namespace DocStamp.Gui
{
        public sealed class DocPaletteControl : UserControl
    {
        private readonly bool _dark;
        private readonly HostColors _colors;
        private readonly SolidColorBrush _badgeBgBrush;
        private readonly SolidColorBrush _badgeFgBrush;
        private readonly SolidColorBrush _selectedBgBrush;
        private readonly SolidColorBrush _hoverBrush;
        private readonly SolidColorBrush _pressedBrush;

        private readonly TextBox _folderBox;
        private readonly ListBox _docList;
        private readonly ComboBox _sheetBox;
        private readonly FlowDocumentScrollViewer _viewer;
        private readonly TextBlock _status;
        private readonly TextBlock _pageLabel;
        private readonly Button _prevButton;
        private readonly Button _nextButton;
        private readonly Button _stampTableButton;
        private TextBox? _insXBox;
        private TextBox? _insYBox;
        private readonly Button _stampTextButton;
        private readonly Button _stampImageButton;
        private readonly CheckBox _formatCheck;
        private readonly ComboBox _tableScaleBox;
        private readonly ComboBox _docTableBox;
        private readonly DockPanel _docTableRow;
        private readonly Button _floatButton;
        private DocumentFloatingWindow? _floatWindow;
        private StackPanel? _topStack;
        private StackPanel? _bottomPanel;
        private Border? _previewBorder;

        private IReadOnlyList<string> _documents = new List<string>();
        private IReadOnlyList<string> _pages = new List<string>();
        private IReadOnlyList<TableData> _docTables = Array.Empty<TableData>();
        private TableData? _table;
        private DocumentContent? _currentContent;
        private int _pageIndex;
        private string? _currentPath;
        private DocKind _currentKind = DocKind.Unknown;
        private bool _updatingSelector;

        public event EventHandler<StampPayload>? StampRequested;

                public Func<string?>? RequestActiveDrawingFolder { get; set; }

        public event EventHandler? FloatingOpened;

        public string HostName { get; private set; } = "CAD";

                public DocPaletteControl(bool? darkUi = null)
        {
            _dark = darkUi ?? false;
            _colors = HostTheme.Apply(this, _dark);
            _badgeBgBrush = HostTheme.Brush(_dark ? "#3A4653" : "#E6ECF5");
            _badgeFgBrush = HostTheme.Brush(_dark ? "#C7D3E3" : "#3B4B61");
            _selectedBgBrush = HostTheme.Brush(_dark ? "#263852" : "#EBF2FD");
            _hoverBrush = HostTheme.Brush(_colors.Hover);
            _pressedBrush = HostTheme.Brush(_colors.Pressed);

            FontFamily = new FontFamily("Segoe UI, Malgun Gothic");
            FontSize = 12;

            Style secondaryBtnStyle = CreateButtonStyle(_colors, _dark, _hoverBrush, _pressedBrush, primary: false, cornerRadius: 4);
            Style primaryBtnStyle = CreateButtonStyle(_colors, _dark, _hoverBrush, _pressedBrush, primary: true, cornerRadius: 4);
            Style listItemStyle = CreateDocListItemStyle();
            Style comboStyle = CreateComboBoxStyle(_colors, _hoverBrush);
            Style comboItemStyle = CreateComboBoxItemStyle(_colors, _hoverBrush, _selectedBgBrush);

            _folderBox = new TextBox
            {
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(7, 2, 7, 2),
                Background = Brushes.Transparent,
                Foreground = _colors.TextBrush,
                CaretBrush = _colors.TextBrush,
                BorderThickness = new Thickness(0),
                FontSize = 11.5,
                ToolTip = "문서 폴더 경로 (Enter로 새로고침)",
            };
            _folderBox.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    RefreshFolder();
                }
            };

            _docList = new ListBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                MaxHeight = 152,
                MinHeight = 84,
                ItemContainerStyle = listItemStyle,
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(_docList, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(_docList, ScrollBarVisibility.Auto);

            _sheetBox = new ComboBox
            {
                MinWidth = 126,
                Height = 28,
                FontSize = 11.5,
                Style = comboStyle,
                ItemContainerStyle = comboItemStyle,
            };

            _prevButton = new Button
            {
                Content = "◀",
                Width = 28,
                Height = 28,
                Margin = new Thickness(4, 0, 0, 0),
                Style = secondaryBtnStyle,
                FontSize = 10,
                ToolTip = "이전 페이지 / 시트",
            };
            _nextButton = new Button
            {
                Content = "▶",
                Width = 28,
                Height = 28,
                Margin = new Thickness(4, 0, 0, 0),
                Style = secondaryBtnStyle,
                FontSize = 10,
                ToolTip = "다음 페이지 / 시트",
            };

            _pageLabel = new TextBlock
            {
                Text = "페이지 0 / 0",
                FontSize = 11,
                Foreground = _colors.SubTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
            };

            _viewer = new FlowDocumentScrollViewer
            {
                IsToolBarVisible = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Malgun Gothic, Consolas, Segoe UI"),
                FontSize = 11.5,
                Background = Brushes.Transparent,
                Foreground = _colors.TextBrush,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2),
                MaxHeight = 130,
            };

            _stampTableButton = new Button
            {
                Content = "표로 보내기",
                Height = 32,
                Style = primaryBtnStyle,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
            };
            _stampTextButton = new Button
            {
                Content = "텍스트로 보내기",
                Height = 32,
                Style = secondaryBtnStyle,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
            };
            _stampImageButton = new Button
            {
                Content = "이미지로 보내기",
                Height = 28,
                Style = secondaryBtnStyle,
                FontSize = 11.5,
                IsEnabled = true,
                Opacity = 1.0,
                Margin = new Thickness(0, 6, 0, 0),
                ToolTip = "현재 문서를 200 DPI 고해상도 이미지로 렌더링해 CAD 도면에 삽입합니다.",
            };

            _floatButton = new Button
            {
                Content = "▣",
                Width = 26,
                Height = 24,
                Style = secondaryBtnStyle,
                FontSize = 11,
                Padding = new Thickness(0),
                ToolTip = "플로팅 원본 창 열기 (다른 모니터 이동 · 항상 위)",
            };

            _formatCheck = new CheckBox
            {
                Content = "원본 서식",
                FontSize = 10.5,
                Foreground = _colors.SubTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                IsChecked = true,
                ToolTip = "켜면 병합·헤더 음영·굵은 글씨·글자색·정렬을 미리보기와 CAD 표에 그대로 옮깁니다. 끄면 배경·병합 없는 CAD 표준 표로 보냅니다.",
            };

            _tableScaleBox = new ComboBox
            {
                MinWidth = 120,
                Height = 26,
                FontSize = 11,
                Style = comboStyle,
                ItemContainerStyle = comboItemStyle,
                Tag = "DocStampScaleBox",
                ToolTip = "CAD 표의 크기 배율입니다. 1:1 표준(×1.0) · 1:200(×0.8) · 1:500(×1.6) · 1:1000(×3.0)",
            };
            _tableScaleBox.Items.Add("1:1 (표준)");
            _tableScaleBox.Items.Add("1:200");
            _tableScaleBox.Items.Add("1:500");
            _tableScaleBox.Items.Add("1:1000");
            _tableScaleBox.SelectedIndex = 0;

            _docTableBox = new ComboBox
            {
                Height = 26,
                FontSize = 11,
                Style = comboStyle,
                ItemContainerStyle = comboItemStyle,
                ToolTip = "문서 안의 특정 표를 골라 미리보거나 CAD 표로 보냅니다.",
            };
            _docTableBox.SelectionChanged += (s, e) => OnDocTableSelectionChanged();

            _docTableRow = new DockPanel
            {
                Margin = new Thickness(0, 0, 0, 6),
                Visibility = Visibility.Collapsed,
            };
            var tblLbl = new TextBlock
            {
                Text = "문서 내 표",
                FontSize = 10.5,
                Foreground = _colors.SubTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 6, 0),
            };
            DockPanel.SetDock(tblLbl, Dock.Left);
            _docTableRow.Children.Add(tblLbl);
            _docTableRow.Children.Add(_docTableBox);

            _status = new TextBlock
            {
                FontSize = 10.5,
                Foreground = _colors.SubTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(2, 6, 2, 0),
            };

            Content = BuildLayout(secondaryBtnStyle);
            Loaded += (s, e) => UpdatePreviewMaxHeight();
            SizeChanged += (s, e) => UpdatePreviewMaxHeight();

            _docList.SelectionChanged += (s, e) => LoadSelectedDocument();
            _sheetBox.SelectionChanged += (s, e) => OnSelectorChanged();
            _prevButton.Click += (s, e) => NavigateStep(-1);
            _nextButton.Click += (s, e) => NavigateStep(1);
            _stampTableButton.Click += (s, e) => RequestTableStamp();
            _stampTextButton.Click += (s, e) => RequestTextStamp();
            _stampImageButton.Click += (s, e) => RequestImageStamp();
            if (_insXBox != null)
            {
                _insXBox.KeyDown += (s, e) =>
                {
                    if (e.Key == Key.Enter)
                    {
                        _insYBox?.Focus();
                        _insYBox?.SelectAll();
                        e.Handled = true;
                    }
                };
            }
            if (_insYBox != null)
            {
                _insYBox.KeyDown += (s, e) =>
                {
                    if (e.Key == Key.Enter)
                    {
                        RequestTableStamp();
                        e.Handled = true;
                    }
                };
            }
            _floatButton.Click += (s, e) => OpenFloating();
            _formatCheck.Checked += (s, e) => ReloadCurrentForFormatting();
            _formatCheck.Unchecked += (s, e) => ReloadCurrentForFormatting();

            SetStatus("독스탬프 (DOCStamp) 준비 완료 — PDF · XLSX · DOCX · HWPX · HWP");
        }

        private UIElement BuildLayout(Style secondaryBtnStyle)
        {
            var root = new Grid { Margin = new Thickness(8, 6, 8, 6) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var topStack = new StackPanel();
            _topStack = topStack;

            var headerPanel = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
            var rightTools = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            rightTools.Children.Add(_formatCheck);
            rightTools.Children.Add(_floatButton);
            DockPanel.SetDock(rightTools, Dock.Right);
            headerPanel.Children.Add(rightTools);

            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock
            {
                Text = "독스탬프 (DOCStamp)",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = _colors.TextBrush,
            });
            titleStack.Children.Add(new TextBlock
            {
                Text = "문서 뷰어 · 표/텍스트/이미지 CAD 스탬프",
                FontSize = 10.5,
                Foreground = _colors.SubTextBrush,
                Margin = new Thickness(0, 1, 0, 0),
            });
            headerPanel.Children.Add(titleStack);

            topStack.Children.Add(headerPanel);
            topStack.Children.Add(new Border { Height = 1, Background = _colors.BorderBrush });

            var folderGrid = new Grid { Margin = new Thickness(0, 8, 0, 6) };
            folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var folderBorder = new Border
            {
                Height = 28,
                Background = _colors.CardBrush,
                BorderBrush = _colors.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Child = _folderBox,
            };
            Grid.SetColumn(folderBorder, 0);
            folderGrid.Children.Add(folderBorder);

            var browseButton = new Button
            {
                Content = "…",
                Width = 28,
                Height = 28,
                Margin = new Thickness(4, 0, 0, 0),
                Style = secondaryBtnStyle,
                ToolTip = "다른 폴더에서 문서 선택",
            };
            var drawingFolderButton = new Button
            {
                Content = "도면 폴더",
                Height = 28,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(4, 0, 0, 0),
                Style = secondaryBtnStyle,
                FontSize = 11,
                ToolTip = "현재 열린 도면(DWG)이 있는 폴더로 이동합니다. 도면을 아직 저장하지 않았다면 안내가 표시됩니다.",
            };
            drawingFolderButton.Click += (s, e) => UseActiveDrawingFolder();
            Grid.SetColumn(drawingFolderButton, 1);
            folderGrid.Children.Add(drawingFolderButton);

            browseButton.Click += (s, e) => BrowseFolder();
            Grid.SetColumn(browseButton, 2);
            folderGrid.Children.Add(browseButton);

            var refreshButton = new Button
            {
                Content = "새로고침",
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(4, 0, 0, 0),
                Style = secondaryBtnStyle,
                FontSize = 11.5,
            };
            refreshButton.Click += (s, e) => RefreshFolder();
            Grid.SetColumn(refreshButton, 3);
            folderGrid.Children.Add(refreshButton);

            topStack.Children.Add(folderGrid);

            topStack.Children.Add(_docList);

            var pageBar = new Grid { Margin = new Thickness(0, 6, 0, 6) };
            pageBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pageBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pageBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pageBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Grid.SetColumn(_sheetBox, 0);
            pageBar.Children.Add(_sheetBox);

            Grid.SetColumn(_prevButton, 1);
            pageBar.Children.Add(_prevButton);

            Grid.SetColumn(_nextButton, 2);
            pageBar.Children.Add(_nextButton);

            Grid.SetColumn(_pageLabel, 3);
            pageBar.Children.Add(_pageLabel);

            topStack.Children.Add(pageBar);
            topStack.Children.Add(_docTableRow);
            Grid.SetRow(topStack, 0);
            root.Children.Add(topStack);

            var previewBorder = new Border
            {
                Background = _colors.CardBrush,
                BorderBrush = _colors.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(4),
                MinHeight = 80,
                MaxHeight = 140,
                VerticalAlignment = VerticalAlignment.Stretch,
                Child = _viewer,
            };
            _previewBorder = previewBorder;
            Grid.SetRow(previewBorder, 1);
            root.Children.Add(previewBorder);

            var bottom = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
            _bottomPanel = bottom;
            var primaryRow = new Grid();
            primaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            primaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            primaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Grid.SetColumn(_stampTableButton, 0);
            primaryRow.Children.Add(_stampTableButton);
            Grid.SetColumn(_stampTextButton, 2);
            primaryRow.Children.Add(_stampTextButton);

            _insXBox = new TextBox
            {
                Width = 78,
                Height = 26,
                FontSize = 11,
                Background = _colors.CardBrush,
                Foreground = _colors.TextBrush,
                BorderBrush = _colors.BorderBrush,
                ToolTip = "삽입점 X (도면 단위). Enter=Y로 이동. 둘 다 비우면 도면에서 클릭 지정.",
            };
            _insYBox = new TextBox
            {
                Width = 78,
                Height = 26,
                FontSize = 11,
                Background = _colors.CardBrush,
                Foreground = _colors.TextBrush,
                BorderBrush = _colors.BorderBrush,
                ToolTip = "삽입점 Y (도면 단위). Enter=표로 보내기 실행.",
            };

            var insRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 2, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            insRow.Children.Add(new TextBlock
            {
                Text = "삽입점 X",
                FontSize = 10.5,
                Foreground = _colors.SubTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
            });
            insRow.Children.Add(_insXBox);
            insRow.Children.Add(new TextBlock
            {
                Text = "Y",
                FontSize = 10.5,
                Foreground = _colors.SubTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 4, 0),
            });
            insRow.Children.Add(_insYBox);

            var scaleRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 2, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            scaleRow.Children.Add(new TextBlock
            {
                Text = "표 축척",
                FontSize = 10.5,
                Foreground = _colors.SubTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            });
            scaleRow.Children.Add(_tableScaleBox);
            bottom.Children.Add(scaleRow);
            bottom.Children.Add(insRow);
            bottom.Children.Add(primaryRow);
            bottom.Children.Add(_stampImageButton);
            bottom.Children.Add(_status);

            Grid.SetRow(bottom, 2);
            root.Children.Add(bottom);

            return root;
        }

        internal static Style CreateButtonStyle(
            HostColors colors,
            bool dark,
            Brush hoverBrush,
            Brush pressedBrush,
            bool primary,
            double cornerRadius)
        {
            var style = new Style(typeof(Button));
            Brush bg = primary ? colors.AccentBrush : colors.CardBrush;
            Brush fg = primary ? Brushes.White : colors.TextBrush;
            Brush border = primary ? colors.AccentBrush : colors.BorderBrush;
            Brush hoverBg = primary ? HostTheme.Brush(dark ? "#639BFF" : "#1F5CD1") : hoverBrush;
            Brush pressBg = primary ? HostTheme.Brush(dark ? "#3A78E6" : "#194BB0") : pressedBrush;

            style.Setters.Add(new Setter(BackgroundProperty, bg));
            style.Setters.Add(new Setter(ForegroundProperty, fg));
            style.Setters.Add(new Setter(BorderBrushProperty, border));
            style.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(CursorProperty, Cursors.Hand));
            style.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
            style.Setters.Add(new Setter(VerticalContentAlignmentProperty, VerticalAlignment.Center));

            var bd = new FrameworkElementFactory(typeof(Border), "Bd");
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
            bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
            bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(cornerRadius));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, new TemplateBindingExtension(HorizontalContentAlignmentProperty));
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, new TemplateBindingExtension(VerticalContentAlignmentProperty));
            bd.AppendChild(cp);

            var template = new ControlTemplate(typeof(Button)) { VisualTree = bd };

            var overTrigger = new Trigger { Property = IsMouseOverProperty, Value = true };
            overTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "Bd"));
            template.Triggers.Add(overTrigger);

            var pressTrigger = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
            pressTrigger.Setters.Add(new Setter(Border.BackgroundProperty, pressBg, "Bd"));
            template.Triggers.Add(pressTrigger);

            var disabledTrigger = new Trigger { Property = IsEnabledProperty, Value = false };
            disabledTrigger.Setters.Add(new Setter(Border.BackgroundProperty, colors.BgBrush, "Bd"));
            template.Triggers.Add(disabledTrigger);

            style.Setters.Add(new Setter(TemplateProperty, template));
            return style;
        }

        internal static Style CreateComboBoxStyle(HostColors colors, Brush hoverBrush)
        {
            var style = new Style(typeof(ComboBox));
            style.Setters.Add(new Setter(BackgroundProperty, colors.CardBrush));
            style.Setters.Add(new Setter(ForegroundProperty, colors.TextBrush));
            style.Setters.Add(new Setter(BorderBrushProperty, colors.BorderBrush));
            style.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(PaddingProperty, new Thickness(8, 2, 24, 2)));
            style.Setters.Add(new Setter(CursorProperty, Cursors.Hand));
            style.Setters.Add(new Setter(SnapsToDevicePixelsProperty, true));

            var toggleBorder = new FrameworkElementFactory(typeof(Border), "TgBd");
            toggleBorder.SetValue(Border.BackgroundProperty, colors.CardBrush);
            toggleBorder.SetValue(Border.BorderBrushProperty, colors.BorderBrush);
            toggleBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            toggleBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));

            var toggleGrid = new FrameworkElementFactory(typeof(Grid));
            var arrowCol = new FrameworkElementFactory(typeof(TextBlock));
            arrowCol.SetValue(TextBlock.TextProperty, "▾");
            arrowCol.SetValue(TextBlock.FontSizeProperty, 11.0);
            arrowCol.SetValue(TextBlock.ForegroundProperty, colors.SubTextBrush);
            arrowCol.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Right);
            arrowCol.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            arrowCol.SetValue(MarginProperty, new Thickness(0, 0, 8, 0));
            toggleGrid.AppendChild(arrowCol);
            toggleBorder.AppendChild(toggleGrid);

            var toggleTemplate = new ControlTemplate(typeof(ToggleButton)) { VisualTree = toggleBorder };
            var tgHover = new Trigger { Property = IsMouseOverProperty, Value = true };
            tgHover.Setters.Add(new Setter(Border.BackgroundProperty, hoverBrush, "TgBd"));
            toggleTemplate.Triggers.Add(tgHover);

            var toggleStyle = new Style(typeof(ToggleButton));
            toggleStyle.Setters.Add(new Setter(TemplateProperty, toggleTemplate));
            toggleStyle.Setters.Add(new Setter(FocusableProperty, false));
            toggleStyle.Setters.Add(new Setter(ButtonBase.ClickModeProperty, ClickMode.Press));

            var rootGrid = new FrameworkElementFactory(typeof(Grid));

            var toggle = new FrameworkElementFactory(typeof(ToggleButton), "ToggleButton");
            toggle.SetValue(StyleProperty, toggleStyle);
            toggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsDropDownOpen")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent),
                Mode = BindingMode.TwoWay,
            });
            rootGrid.AppendChild(toggle);

            var cp = new FrameworkElementFactory(typeof(ContentPresenter), "ContentSite");
            cp.SetValue(IsHitTestVisibleProperty, false);
            cp.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ComboBox.SelectionBoxItemProperty));
            cp.SetValue(ContentPresenter.ContentTemplateProperty, new TemplateBindingExtension(ComboBox.SelectionBoxItemTemplateProperty));
            cp.SetValue(ContentPresenter.ContentTemplateSelectorProperty, new TemplateBindingExtension(ItemsControl.ItemTemplateSelectorProperty));
            cp.SetValue(MarginProperty, new Thickness(8, 2, 24, 2));
            cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
            cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            cp.SetValue(TextBlock.ForegroundProperty, colors.TextBrush);
            rootGrid.AppendChild(cp);

            var itemsPresenter = new FrameworkElementFactory(typeof(ItemsPresenter));
            itemsPresenter.SetValue(KeyboardNavigation.DirectionalNavigationProperty, KeyboardNavigationMode.Contained);

            var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
            scroll.SetValue(ScrollViewer.CanContentScrollProperty, true);
            scroll.AppendChild(itemsPresenter);

            var dropBorder = new FrameworkElementFactory(typeof(Border));
            dropBorder.SetValue(Border.BackgroundProperty, colors.CardBrush);
            dropBorder.SetValue(Border.BorderBrushProperty, colors.BorderBrush);
            dropBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            dropBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            dropBorder.SetValue(Border.PaddingProperty, new Thickness(2));
            dropBorder.SetBinding(MinWidthProperty, new Binding("ActualWidth")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent),
            });
            dropBorder.SetValue(MaxHeightProperty, 240.0);
            dropBorder.AppendChild(scroll);

            var popup = new FrameworkElementFactory(typeof(Popup), "PART_Popup");
            popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
            popup.SetValue(Popup.IsOpenProperty, new TemplateBindingExtension(ComboBox.IsDropDownOpenProperty));
            popup.SetValue(Popup.FocusableProperty, false);
            popup.SetValue(Popup.AllowsTransparencyProperty, true);
            popup.SetValue(Popup.PopupAnimationProperty, PopupAnimation.Slide);
            popup.AppendChild(dropBorder);
            rootGrid.AppendChild(popup);

            style.Setters.Add(new Setter(TemplateProperty, new ControlTemplate(typeof(ComboBox)) { VisualTree = rootGrid }));
            return style;
        }

        internal static Style CreateComboBoxItemStyle(HostColors colors, Brush hoverBrush, Brush selectedBrush)
        {
            var style = new Style(typeof(ComboBoxItem));
            style.Setters.Add(new Setter(ForegroundProperty, colors.TextBrush));
            style.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(PaddingProperty, new Thickness(8, 5, 8, 5)));
            style.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Left));

            var bd = new FrameworkElementFactory(typeof(Border), "Bd");
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            bd.AppendChild(cp);

            var template = new ControlTemplate(typeof(ComboBoxItem)) { VisualTree = bd };
            var over = new Trigger { Property = IsMouseOverProperty, Value = true };
            over.Setters.Add(new Setter(Border.BackgroundProperty, hoverBrush, "Bd"));
            template.Triggers.Add(over);

            var sel = new Trigger { Property = ComboBoxItem.IsSelectedProperty, Value = true };
            sel.Setters.Add(new Setter(Border.BackgroundProperty, selectedBrush, "Bd"));
            template.Triggers.Add(sel);

            style.Setters.Add(new Setter(TemplateProperty, template));
            return style;
        }

        private Style CreateDocListItemStyle()
        {
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(BorderBrushProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(PaddingProperty, new Thickness(6, 5, 8, 5)));
            style.Setters.Add(new Setter(MarginProperty, new Thickness(0, 1, 0, 1)));
            style.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(CursorProperty, Cursors.Hand));

            var bd = new FrameworkElementFactory(typeof(Border), "Bd");
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
            bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
            bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, new TemplateBindingExtension(HorizontalContentAlignmentProperty));
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);

            var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = bd };

            var overTrigger = new Trigger { Property = IsMouseOverProperty, Value = true };
            overTrigger.Setters.Add(new Setter(Border.BackgroundProperty, _hoverBrush, "Bd"));
            template.Triggers.Add(overTrigger);

            var selTrigger = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
            selTrigger.Setters.Add(new Setter(Border.BackgroundProperty, _selectedBgBrush, "Bd"));
            selTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, _colors.AccentBrush, "Bd"));
            template.Triggers.Add(selTrigger);

            style.Setters.Add(new Setter(TemplateProperty, template));
            return style;
        }

        public void SetHostName(string host)
        {
            HostName = host ?? "CAD";
            SetStatus("호스트: " + HostName + " — 독스탬프 (DOCStamp) 준비 완료");
        }

        public void SetStatus(string message)
        {
            _status.Text = message;
        }

        private void BrowseFolder()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "독스탬프 (DOCStamp) — 폴더 안의 문서 또는 도장을 하나 선택하세요",
                Filter = "지원 문서·도장|*.pdf;*.xlsx;*.xlsm;*.docx;*.hwpx;*.hwp;*.png;*.jpg;*.jpeg;*.bmp|모든 파일|*.*",
                CheckFileExists = true,
            };
            if (!string.IsNullOrWhiteSpace(_folderBox.Text) && Directory.Exists(_folderBox.Text))
            {
                dlg.InitialDirectory = _folderBox.Text;
            }

            if (dlg.ShowDialog() == true)
            {
                _folderBox.Text = Path.GetDirectoryName(dlg.FileName) ?? string.Empty;
                RefreshFolder();
                SelectDocument(dlg.FileName);
            }
        }

                private void UseActiveDrawingFolder()
        {
            if (RequestActiveDrawingFolder == null)
            {
                SetStatus("도면 폴더 연동은 CAD 안에서 도면을 열었을 때 사용할 수 있습니다.");
                return;
            }

            string? folder = RequestActiveDrawingFolder();
            if (folder == null || folder.Trim().Length == 0 || !Directory.Exists(folder))
            {
                SetStatus("도면이 아직 저장되지 않아 폴더를 알 수 없습니다. 도면을 저장한 뒤 다시 눌러 주세요.");
                return;
            }

            SetFolder(folder);
        }

        public void SetFolder(string folder)
        {
            _folderBox.Text = folder ?? string.Empty;
            RefreshFolder();
        }

        public void RefreshFolder()
        {
            string folder = _folderBox.Text?.Trim() ?? string.Empty;
            string? previousPath = _currentPath;

            var found = new List<string>(DocumentProbe.ListDocuments(folder, false));
            var ordered = new List<string>(found.Count);
            foreach (string sampleName in DocStampSamples.FileNames)
            {
                string? match = found.FirstOrDefault(p =>
                    string.Equals(Path.GetFileName(p), sampleName, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    ordered.Add(match);
                }
            }

            foreach (string path in found)
            {
                if (!ordered.Contains(path))
                {
                    ordered.Add(path);
                }
            }

            _documents = ordered;
            _docList.Items.Clear();

            foreach (string doc in _documents)
            {
                _docList.Items.Add(BuildDocumentRowSafe(doc));
            }

            if (_documents.Count == 0)
            {
                _currentPath = null;
                _pages = new List<string>();
                _table = null;
                _currentContent = null;
                _sheetBox.Items.Clear();
                SetPreviewMessage("폴더에 표시할 문서가 없습니다.\n지원 형식: XLSX, PDF, HWPX, DOCX, HWP");
                _pageLabel.Text = "페이지 0 / 0";
                SetStatus("0개 문서 · " + folder);
                return;
            }

            if (previousPath != null)
            {
                int prevIdx = FindIndexByPath(previousPath);
                if (prevIdx >= 0)
                {
                    _docList.SelectedIndex = prevIdx;
                    return;
                }
            }

            int pdfIdx = -1;
            for (int i = 0; i < _documents.Count; i++)
            {
                if (string.Equals(Path.GetFileName(_documents[i]), "현장_시방서.pdf", StringComparison.OrdinalIgnoreCase))
                {
                    pdfIdx = i;
                    break;
                }
            }

            _docList.SelectedIndex = pdfIdx >= 0 ? pdfIdx : 0;
        }

                private UIElement BuildDocumentRowSafe(string path)
        {
            try
            {
                return BuildDocumentRow(path);
            }
            catch (Exception)
            {
                return new TextBlock
                {
                    Text = Path.GetFileName(path) + "  · 열 수 없음 (다른 프로그램이 쓰는 중이거나 손상됨)",
                    Margin = new Thickness(8, 6, 8, 6),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = path,
                };
            }
        }

        private UIElement BuildDocumentRow(string path)
        {
            DocumentSummary summary;
            try
            {
                summary = DocumentProbe.Inspect(path);
            }
            catch
            {
                summary = new DocumentSummary(path, DocumentProbe.Detect(path), 1, 0);
            }

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string badgeText = KindBadge(summary.Kind);
            var badge = new Border
            {
                Background = _badgeBgBrush,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1, 5, 1),
                MinWidth = 42,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 9.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = _badgeFgBrush,
                    TextAlignment = TextAlignment.Center,
                },
            };
            Grid.SetColumn(badge, 0);
            row.Children.Add(badge);

            var nameBlock = new TextBlock
            {
                Text = summary.FileName,
                FontSize = 11.5,
                Foreground = _colors.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(nameBlock, 1);
            row.Children.Add(nameBlock);

            var pageBlock = new TextBlock
            {
                Text = Math.Max(1, summary.Pages) + "p",
                FontSize = 10.5,
                Foreground = _colors.SubTextBrush,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(pageBlock, 2);
            row.Children.Add(pageBlock);

            return row;
        }

        private static string KindBadge(DocKind kind)
        {
            return kind switch
            {
                DocKind.Xlsx => "XLSX",
                DocKind.Pdf => "PDF",
                DocKind.Hwpx => "HWPX",
                DocKind.Docx => "DOCX",
                DocKind.Hwp => "HWP",
                DocKind.Image => "IMG",
                _ => "DOC",
            };
        }

        private int FindIndexByPath(string path)
        {
            for (int i = 0; i < _documents.Count; i++)
            {
                if (string.Equals(_documents[i], path, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }

        private void SelectDocument(string path)
        {
            int idx = FindIndexByPath(path);
            if (idx >= 0)
            {
                _docList.SelectedIndex = idx;
            }
        }

        private void LoadSelectedDocument()
        {
            int index = _docList.SelectedIndex;
            if (index < 0 || index >= _documents.Count)
            {
                return;
            }

            string path = _documents[index];
            _currentPath = path;
            _currentKind = DocumentProbe.Detect(path);
            _stampTextButton.Content = _currentKind == DocKind.Image ? "CAD 객체로 보내기" : "텍스트로 보내기";
            _pageIndex = 0;
            _table = null;
            _docTables = Array.Empty<TableData>();
            _docTableRow.Visibility = Visibility.Collapsed;
            _currentContent = null;
            _pages = new List<string>();
            SetPreviewMessage(string.Empty);

            try
            {
                if (_currentKind == DocKind.Image)
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.UriSource = new Uri(path, UriKind.Absolute);
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    bmp.Freeze();

                    _updatingSelector = true;
                    _sheetBox.Items.Clear();
                    _sheetBox.Items.Add("IMG · 도장/이미지");
                    _sheetBox.SelectedIndex = 0;
                    _updatingSelector = false;

                    _prevButton.IsEnabled = false;
                    _nextButton.IsEnabled = false;
                    _pageLabel.Text = $"{bmp.PixelWidth}×{bmp.PixelHeight}px";

                    var previewImg = new Image
                    {
                        Source = bmp,
                        Stretch = Stretch.Uniform,
                        MaxHeight = 104,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    };
                    var previewBox = new Border
                    {
                        Background = Brushes.White,
                        Padding = new Thickness(6),
                        CornerRadius = new CornerRadius(4),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Child = previewImg,
                    };
                    _viewer.Document = new FlowDocument(new BlockUIContainer(previewBox))
                    {
                        PagePadding = new Thickness(4),
                    };
                    SetStatus(Path.GetFileName(path) + " — 도장/이미지 (CAD 객체·래스터 삽입 가능)");
                    return;
                }

                if (_currentKind == DocKind.Xlsx)
                {
                    IReadOnlyList<string> names = XlsxReader.SheetNames(path);
                    _updatingSelector = true;
                    _sheetBox.Items.Clear();
                    foreach (string name in names)
                    {
                        _sheetBox.Items.Add(name);
                    }

                    if (names.Count > 0)
                    {
                        _sheetBox.SelectedIndex = 0;
                    }

                    _updatingSelector = false;
                    ReloadSheet();
                    return;
                }

                bool preserveFormatting = _formatCheck.IsChecked == true;
                LoadedDocument loaded = DocumentLoader.Load(path, preserveFormatting);
                _pages = loaded.Pages;
                _currentKind = loaded.Kind;

                if ((_currentKind == DocKind.Hwp && preserveFormatting)
                    || _currentKind == DocKind.Hwpx
                    || _currentKind == DocKind.Docx)
                {
                    try
                    {
                        _currentContent = DocumentContentBuilder.Build(path, preserveFormatting);
                    }
                    catch (Exception)
                    {
                        _currentContent = null;
                    }
                }

                PopulatePageSelector(_currentKind, _pages.Count);
                PopulateDocTableSelector(path, _currentKind, preserveFormatting);
                ShowPage(0);

                string fileName = Path.GetFileName(path);
                if (loaded.AutoConverted)
                {
                    SetStatus(fileName + " — " + loaded.Note
                              + (loaded.FormattingPreserved ? " · 서식 포함 · 표 " + loaded.Tables + "개" : " · 텍스트만"));
                }
                else if (!string.IsNullOrEmpty(loaded.Note))
                {
                    SetStatus(fileName + " — " + loaded.Note);
                }
                else
                {
                    SetStatus(fileName + " — 페이지 표시");
                }
            }
            catch (Exception ex)
            {
                SetPreviewMessage("판독 실패: " + ex.Message);
                _pageLabel.Text = "페이지 0 / 0";
                SetStatus("오류: " + ex.GetType().Name);
            }
            finally
            {
                UpdatePreviewMaxHeight();
            }
        }

        private void PopulatePageSelector(DocKind kind, int count)
        {
            int safeCount = Math.Max(1, count);
            string badge = KindBadge(kind);

            _updatingSelector = true;
            _sheetBox.Items.Clear();
            if (safeCount == 1)
            {
                _sheetBox.Items.Add(badge + " · 1페이지");
            }
            else
            {
                for (int i = 0; i < safeCount; i++)
                {
                    _sheetBox.Items.Add(badge + " · " + safeCount + "페이지 (" + (i + 1) + "p)");
                }
            }

            if (_sheetBox.Items.Count > 0)
            {
                _sheetBox.SelectedIndex = 0;
            }

            _updatingSelector = false;
        }

        private void PopulateDocTableSelector(string path, DocKind kind, bool preserveFormatting)
        {
            _docTables = Array.Empty<TableData>();
            _updatingSelector = true;
            _docTableBox.Items.Clear();

            if (kind == DocKind.Hwpx || kind == DocKind.Docx || kind == DocKind.Hwp)
            {
                IReadOnlyList<TableData> extracted = DocumentContentBuilder.ExtractTables(path, kind, preserveFormatting);
                if (extracted.Count > 0)
                {
                    _docTables = extracted;
                    _docTableBox.Items.Add($"전체 문서 (표 {extracted.Count}개 포함)");
                    for (int i = 0; i < extracted.Count; i++)
                    {
                        TableData t = extracted[i];
                        string hint = FirstHeaderSnippet(t);
                        string label = string.IsNullOrEmpty(hint)
                            ? $"표 {i + 1} · {t.RowCount}행×{t.ColumnCount}열"
                            : $"표 {i + 1} · {t.RowCount}×{t.ColumnCount} ({hint})";
                        _docTableBox.Items.Add(label);
                    }
                    _docTableBox.SelectedIndex = 0;
                    _docTableRow.Visibility = Visibility.Visible;
                }
                else
                {
                    _docTableRow.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                _docTableRow.Visibility = Visibility.Collapsed;
            }

            _updatingSelector = false;
        }

        private static string FirstHeaderSnippet(TableData table)
        {
            if (table.RowCount == 0 || table.Rows[0].Count == 0) return string.Empty;
            var parts = new List<string>(2);
            foreach (string cell in table.Rows[0])
            {
                string trimmed = (cell ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                if (trimmed.Length == 0) continue;
                parts.Add(trimmed.Length > 10 ? trimmed.Substring(0, 10) + "…" : trimmed);
                if (parts.Count >= 2) break;
            }
            return string.Join(", ", parts);
        }

        private void OnDocTableSelectionChanged()
        {
            if (_updatingSelector || _currentPath == null) return;
            int idx = _docTableBox.SelectedIndex;
            if (idx <= 0 || idx - 1 >= _docTables.Count)
            {
                if (_pages.Count > 0) ShowPage(_pageIndex);
                return;
            }

            TableData chosen = _docTables[idx - 1];
            RenderTablePreview(chosen);
            SetStatus($"{Path.GetFileName(_currentPath)} — 표 {idx}/{_docTables.Count} 선택 ({chosen.RowCount}행 × {chosen.ColumnCount}열)");
        }

        private void OnSelectorChanged()
        {
            if (_updatingSelector || _currentPath == null)
            {
                return;
            }

            if (_currentKind == DocKind.Xlsx)
            {
                ReloadSheet();
            }
            else if (_sheetBox.SelectedIndex >= 0)
            {
                ShowPage(_sheetBox.SelectedIndex);
            }
        }

        private void NavigateStep(int delta)
        {
            if (_currentPath == null)
            {
                return;
            }

            if (_currentKind == DocKind.Xlsx)
            {
                if (_sheetBox.Items.Count <= 1)
                {
                    return;
                }

                int next = Math.Max(0, Math.Min(_sheetBox.SelectedIndex + delta, _sheetBox.Items.Count - 1));
                _sheetBox.SelectedIndex = next;
                return;
            }

            ShowPage(_pageIndex + delta);
        }

                private void ReloadCurrentForFormatting()
        {
            if (_currentPath == null)
            {
                return;
            }

            if (_currentKind == DocKind.Xlsx)
            {
                if (_table == null)
                {
                    ReloadSheet();
                }
                else
                {
                    RenderTablePreview(_table);
                }

                if (_table != null && _table.HasNote)
                {
                    return;
                }
            }
            else if (_currentKind == DocKind.Hwp || _currentKind == DocKind.Hwpx || _currentKind == DocKind.Docx)
            {
                SetStatus("서식 옵션 변경 → 다시 변환 중…");
                LoadSelectedDocument();
                return;
            }
            else
            {
                return;
            }

            SetStatus(_formatCheck.IsChecked == true
                ? "원본 서식 켬 — 병합·음영·굵기·정렬을 미리보기와 표 보내기에 반영합니다."
                : "원본 서식 끔 — 배경·병합 없는 CAD 표준 표로 보냅니다.");
        }

        private void ReloadSheet()
        {
            if (_currentPath == null || _currentKind != DocKind.Xlsx)
            {
                return;
            }

            string? sheet = _sheetBox.SelectedItem as string;
            try
            {
                _table = XlsxReader.Read(_currentPath, sheet);
                RenderTablePreview(_table);
                if (_table.HasNote)
                {
                    SetStatus(_table.Note!);
                    _prevButton.IsEnabled = false;
                    _nextButton.IsEnabled = false;
                    return;
                }
                int idx = Math.Max(0, _sheetBox.SelectedIndex) + 1;
                int total = Math.Max(1, _sheetBox.Items.Count);
                _pageLabel.Text = "시트 " + idx + " / " + total;
                _prevButton.IsEnabled = idx > 1;
                _nextButton.IsEnabled = idx < total;
                SetStatus(Path.GetFileName(_currentPath) + " — " + _table.SheetName + " (" + _table.RowCount + "행 × " + _table.ColumnCount + "열)");
            }
            catch (Exception ex)
            {
                SetPreviewMessage("시트 판독 실패: " + ex.Message);
            }
        }

        private static string PreviewTable(TableData table)
        {
            var sb = new StringBuilder();
            int rows = Math.Min(table.RowCount, 400);
            for (int r = 0; r < rows; r++)
            {
                IReadOnlyList<string> row = table.Rows[r];
                for (int c = 0; c < row.Count; c++)
                {
                    if (c > 0)
                    {
                        sb.Append(" | ");
                    }

                    sb.Append(row[c]);
                }

                sb.Append('\n');
            }

            if (table.RowCount > rows)
            {
                sb.Append("… (" + (table.RowCount - rows) + "행 생략)\n");
            }

            return sb.ToString();
        }

        private void ShowPage(int index)
        {
            if (_pages.Count == 0)
            {
                SetPreviewMessage("(표시할 페이지 없음)");
                _pageLabel.Text = "페이지 0 / 0";
                _prevButton.IsEnabled = false;
                _nextButton.IsEnabled = false;
                return;
            }

            _pageIndex = Math.Max(0, Math.Min(index, _pages.Count - 1));
            RenderPageOrContent(_pages[_pageIndex]);
            _pageLabel.Text = "페이지 " + (_pageIndex + 1) + " / " + _pages.Count;
            _prevButton.IsEnabled = _pageIndex > 0;
            _nextButton.IsEnabled = _pageIndex < _pages.Count - 1;

            if (_sheetBox.Items.Count > _pageIndex && _sheetBox.SelectedIndex != _pageIndex)
            {
                _updatingSelector = true;
                _sheetBox.SelectedIndex = _pageIndex;
                _updatingSelector = false;
            }

            if (_currentPath != null)
            {
                SetStatus(Path.GetFileName(_currentPath) + " — 페이지 표시");
            }
        }

        private void SetPreviewMessage(string text)
        {
            var doc = new FlowDocument
            {
                PagePadding = new Thickness(6),
                FontFamily = new FontFamily("Malgun Gothic, Consolas, Segoe UI"),
                FontSize = 11.5,
                Foreground = _colors.TextBrush,
            };
            if (!string.IsNullOrEmpty(text))
            {
                foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
                {
                    doc.Blocks.Add(new Paragraph(new Run(line)) { Margin = new Thickness(0, 0, 0, 2) });
                }
            }

            _viewer.Document = doc;
        }

        private void RenderTablePreview(TableData table)
        {
            var doc = new FlowDocument
            {
                PagePadding = new Thickness(4),
                PageWidth = Math.Max(320, table.ColumnCount * 82),
                FontFamily = new FontFamily("Malgun Gothic, Consolas, Segoe UI"),
                FontSize = 11.0,
                Foreground = _colors.TextBrush,
            };

            if (table.RowCount == 0 || table.ColumnCount == 0)
            {
                doc.Blocks.Add(new Paragraph(new Run("(빈 시트)")));
                _viewer.Document = doc;
                return;
            }

            int maxRows = Math.Min(table.RowCount, 120);
            var rows = new List<IReadOnlyList<string>>(maxRows);
            for (int r = 0; r < maxRows; r++)
            {
                rows.Add(table.Rows[r]);
            }

            doc.Blocks.Add(BuildFlowTable(
                rows,
                table.ColumnCount,
                hasHeader: true,
                keepFormat: _formatCheck.IsChecked == true,
                merges: table.Merges,
                styles: table.CellStyles));
            if (table.RowCount > maxRows)
            {
                doc.Blocks.Add(new Paragraph(new Run("… (" + (table.RowCount - maxRows) + "행 생략)"))
                {
                    Foreground = _colors.SubTextBrush,
                    FontSize = 10.5,
                    Margin = new Thickness(0, 4, 0, 0),
                });
            }

            _viewer.Document = doc;
        }

        private void RenderPageOrContent(string pageText)
        {
            bool useRichBlocks = _currentContent != null
                && _currentContent.Blocks.Count > 0
                && (_currentContent.Formatted || _currentContent.TableCount > 0);

            if (!useRichBlocks)
            {
                SetPreviewMessage(pageText ?? string.Empty);
                return;
            }

            var doc = new FlowDocument
            {
                PagePadding = new Thickness(6),
                FontFamily = new FontFamily("Malgun Gothic, Segoe UI"),
                FontSize = 11.5,
                Foreground = _colors.TextBrush,
            };

            int renderedBlocks = 0;
            foreach (RichBlock block in _currentContent!.Blocks)
            {
                if (renderedBlocks >= 220)
                {
                    doc.Blocks.Add(new Paragraph(new Run("… (전체 내용은 상단 ▣ 플로팅 원본에서 확인할 수 있습니다)"))
                    {
                        Foreground = _colors.SubTextBrush,
                        FontSize = 10.5,
                        Margin = new Thickness(0, 6, 0, 0),
                    });
                    break;
                }

                if (block is RichParaBlock pb)
                {
                    var para = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
                    para.TextAlignment = pb.Paragraph.Align switch
                    {
                        1 => TextAlignment.Left,
                        2 => TextAlignment.Right,
                        3 => TextAlignment.Center,
                        _ => TextAlignment.Left,
                    };

                    foreach (RichRun r in pb.Paragraph.Runs)
                    {
                        var run = new Run(r.Text ?? string.Empty);
                        if (r.Bold) run.FontWeight = FontWeights.Bold;
                        if (r.Italic) run.FontStyle = FontStyles.Italic;
                        if (r.Underline) run.TextDecorations = TextDecorations.Underline;
                        if (r.FontSizePt > 0) run.FontSize = Math.Max(9.5, Math.Min(16.0, r.FontSizePt * 1.1));
                        if (!string.IsNullOrEmpty(r.ColorHex) && r.ColorHex != "#000000")
                        {
                            try
                            {
                                Color col = (Color)ColorConverter.ConvertFromString(r.ColorHex);
                                uint parsedRgb = ((uint)col.R << 16) | ((uint)col.G << 8) | col.B;
                                run.Foreground = BrushFromRgb(TableTextContrast.ReadableTextRgb(SurfaceBackgroundRgb(), parsedRgb));
                            }
                            catch (FormatException)
                            {
                            }
                        }

                        para.Inlines.Add(run);
                    }

                    doc.Blocks.Add(para);
                    renderedBlocks++;
                }
                else if (block is RichTableBlock tb && tb.Table.Rows.Count > 0)
                {
                    int maxRows = Math.Min(tb.Table.Rows.Count, 60);
                    var rows = new List<IReadOnlyList<string>>(maxRows);
                    for (int r = 0; r < maxRows; r++)
                    {
                        rows.Add(tb.Table.Rows[r]);
                    }

                    doc.Blocks.Add(BuildFlowTable(
                        rows,
                        Math.Max(1, tb.Table.Columns),
                        hasHeader: true,
                        keepFormat: _formatCheck.IsChecked == true,
                        merges: tb.Table.Merges,
                        styles: tb.Table.CellStyles));
                    renderedBlocks++;
                }
            }

            _viewer.Document = doc;
        }

                private Table BuildFlowTable(
            IReadOnlyList<IReadOnlyList<string>> rows,
            int columnCount,
            bool hasHeader,
            bool keepFormat = false,
            IReadOnlyList<TableMergeRange>? merges = null,
            IReadOnlyDictionary<(int Row, int Col), TableCellStyle>? styles = null)
        {
            var table = new Table
            {
                CellSpacing = 0,
                BorderBrush = _colors.BorderBrush,
                BorderThickness = new Thickness(0.8),
                Margin = new Thickness(0, 3, 0, 5),
            };

            int cols = Math.Max(1, columnCount);
            const double previewWidth = 268.0;
            const double minimumColumnRatio = 0.65;
            var columnWeights = new double[cols];
            double totalWeight = 0.0;
            for (int c = 0; c < cols; c++)
            {
                double maxDisplayWidth = 1.0;
                for (int r = 0; r < rows.Count; r++)
                {
                    IReadOnlyList<string> row = rows[r];
                    if (c < row.Count)
                    {
                        maxDisplayWidth = Math.Max(maxDisplayWidth, DocStampLayout.DisplayWidth(row[c] ?? string.Empty));
                    }
                }

                columnWeights[c] = maxDisplayWidth;
                totalWeight += maxDisplayWidth;
            }

            var columnWidths = new double[cols];
            var widthAssigned = new bool[cols];
            double minimumColumnWidth = previewWidth / cols * minimumColumnRatio;
            double remainingWidth = previewWidth;
            double remainingWeight = totalWeight;
            int remainingColumns = cols;
            while (remainingColumns > 0)
            {
                bool assignedMinimum = false;
                for (int c = 0; c < cols; c++)
                {
                    if (widthAssigned[c])
                    {
                        continue;
                    }

                    double proposedWidth = remainingWeight > 0.0
                        ? remainingWidth * columnWeights[c] / remainingWeight
                        : remainingWidth / remainingColumns;
                    if (proposedWidth < minimumColumnWidth)
                    {
                        columnWidths[c] = minimumColumnWidth;
                        widthAssigned[c] = true;
                        remainingWidth -= minimumColumnWidth;
                        remainingWeight -= columnWeights[c];
                        remainingColumns--;
                        assignedMinimum = true;
                    }
                }

                if (!assignedMinimum)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        if (!widthAssigned[c])
                        {
                            columnWidths[c] = remainingWeight > 0.0
                                ? remainingWidth * columnWeights[c] / remainingWeight
                                : remainingWidth / remainingColumns;
                            widthAssigned[c] = true;
                        }
                    }

                    break;
                }
            }

            double allocatedWidth = 0.0;
            int widestColumn = 0;
            for (int c = 0; c < cols; c++)
            {
                allocatedWidth += columnWidths[c];
                if (columnWeights[c] > columnWeights[widestColumn])
                {
                    widestColumn = c;
                }
            }
            columnWidths[widestColumn] += previewWidth - allocatedWidth;

            for (int c = 0; c < cols; c++)
            {
                double colPx = columnWidths[c];
                table.Columns.Add(new TableColumn { Width = new GridLength(colPx, GridUnitType.Pixel) });
            }

            List<TableMergeRange> spans = keepFormat
                ? ClampPreviewMerges(merges, rows.Count, cols)
                : new List<TableMergeRange>();
            var owner = new int[rows.Count, cols];
            for (int r = 0; r < rows.Count; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    owner[r, c] = -1;
                }
            }

            for (int i = 0; i < spans.Count; i++)
            {
                TableMergeRange m = spans[i];
                for (int r = m.StartRow; r <= m.EndRow; r++)
                {
                    for (int c = m.StartCol; c <= m.EndCol; c++)
                    {
                        owner[r, c] = i;
                    }
                }
            }

            var group = new TableRowGroup();
            for (int r = 0; r < rows.Count; r++)
            {
                IReadOnlyList<string> src = rows[r];
                bool headerRow = hasHeader && r == 0;
                var tr = new TableRow();
                if (headerRow && keepFormat)
                {
                    tr.Background = _selectedBgBrush;
                }

                int c = 0;
                while (c < cols)
                {
                    int idx = owner[r, c];
                    if (idx < 0)
                    {
                        string text = c < src.Count ? (src[c] ?? string.Empty) : string.Empty;
                        tr.Cells.Add(BuildFlowCell(text, 1, headerRow, keepFormat, StyleAt(styles, r, c), new Thickness(0.5)));
                        c++;
                        continue;
                    }

                    TableMergeRange m = spans[idx];
                    int span = m.EndCol - c + 1;
                    if (r == m.StartRow && c == m.StartCol)
                    {
                        string text = c < src.Count ? (src[c] ?? string.Empty) : string.Empty;
                        var anchorBorder = new Thickness(0.5, 0.5, 0.5, m.EndRow > r ? 0 : 0.5);
                        tr.Cells.Add(BuildFlowCell(text, span, headerRow, keepFormat, StyleAt(styles, r, c), anchorBorder));
                    }
                    else
                    {
                        var coveredBorder = new Thickness(0.5, 0, 0.5, m.EndRow > r ? 0 : 0.5);
                        tr.Cells.Add(BuildFlowCell(string.Empty, span, false, keepFormat, StyleAt(styles, m.StartRow, m.StartCol), coveredBorder));
                    }

                    c = m.EndCol + 1;
                }

                group.Rows.Add(tr);
            }

            table.RowGroups.Add(group);
            return table;
        }

        private TableCell BuildFlowCell(string text, int colSpan, bool headerRow, bool keepFormat, TableCellStyle? style, Thickness border)
        {
            var p = new Paragraph(new Run(text))
            {
                Margin = new Thickness(0),
                FontSize = 9.5,
                FontWeight = headerRow && keepFormat ? FontWeights.SemiBold : FontWeights.Normal,
                TextAlignment = TextAlignment.Center,
                Foreground = _colors.TextBrush,
            };

            if (keepFormat && style != null)
            {
                if (style.Bold)
                {
                    p.FontWeight = FontWeights.Bold;
                }

                if (style.TextRgb is not null || style.FillRgb is not null)
                {
                    uint background = style.FillRgb ?? SurfaceBackgroundRgb();
                    p.Foreground = BrushFromRgb(TableTextContrast.ReadableTextRgb(background, style.TextRgb));
                }

                p.TextAlignment = style.Align switch
                {
                    TableCellAlign.Left => TextAlignment.Left,
                    TableCellAlign.Right => TextAlignment.Right,
                    _ => TextAlignment.Center,
                };
            }

            if (headerRow && keepFormat && style?.FillRgb == null)
            {
                Color selectedColor = _selectedBgBrush.Color;
                uint selectedBackground = ((uint)selectedColor.R << 16) | ((uint)selectedColor.G << 8) | selectedColor.B;
                p.Foreground = BrushFromRgb(TableTextContrast.ReadableTextRgb(selectedBackground, style?.TextRgb));
            }

            var cell = new TableCell(p)
            {
                ColumnSpan = colSpan,
                BorderBrush = _colors.BorderBrush,
                BorderThickness = border,
                Padding = new Thickness(3, 2, 3, 2),
            };

            if (keepFormat && style?.FillRgb is uint fillRgb)
            {
                cell.Background = BrushFromRgb(fillRgb);
            }

            return cell;
        }

        private static TableCellStyle? StyleAt(IReadOnlyDictionary<(int Row, int Col), TableCellStyle>? styles, int row, int col)
        {
            if (styles != null && styles.TryGetValue((row, col), out var style))
            {
                return style;
            }

            return null;
        }

                private static SolidColorBrush BrushFromRgb(uint rgb)
        {
            var brush = new SolidColorBrush(Color.FromRgb(
                (byte)((rgb >> 16) & 0xFF),
                (byte)((rgb >> 8) & 0xFF),
                (byte)(rgb & 0xFF)));
            brush.Freeze();
            return brush;
        }

        private uint SurfaceBackgroundRgb()
        {
            Color c = _colors.CardBrush.Color;
            return ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        }

                private static List<TableMergeRange> ClampPreviewMerges(IReadOnlyList<TableMergeRange>? merges, int rowCount, int colCount)
        {
            return new List<TableMergeRange>(TableMergePlanner.Plan(merges, rowCount, colCount));
        }

                public void OpenFloating()
        {
            if (_currentPath == null)
            {
                SetStatus("문서를 먼저 선택하세요.");
                return;
            }

            if (_floatWindow == null)
            {
                _floatWindow = new DocumentFloatingWindow(_dark);
                _floatWindow.StampRequested += (s, payload) => Raise(payload);
                _floatWindow.Closed += (s, e) => _floatWindow = null;
            }

            try
            {
                _floatWindow.LoadDocument(_currentPath, _formatCheck.IsChecked == true);
                SetStatus("플로팅 원본 창 열림 — " + Path.GetFileName(_currentPath));
                FloatingOpened?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                SetStatus("플로팅 창 열기 실패: " + ex.Message);
            }
        }

                public bool IsFloatingOpen => _floatWindow != null && _floatWindow.IsVisible;

                private double SelectedTableScale()
            => DocStampLayout.ResolveScaleMultiplier(SelectedTableScaleLabel());

                private string SelectedTableScaleLabel()
        {
            string preset = _tableScaleBox.SelectedItem as string ?? "1:1 (표준)";
            string[] parts = preset.Split(new[] { ' ', '(' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0] : "1:1";
        }

        private void RequestTableStamp()
        {
            if (_currentPath == null)
            {
                SetStatus("문서를 먼저 선택하세요.");
                return;
            }

            TableData? table;
            if (_currentKind == DocKind.Xlsx)
            {
                if (_table == null)
                {
                    ReloadSheet();
                }

                table = _table;
            }
            else
            {
                int selectedTableIdx = _docTableBox.SelectedIndex - 1;
                if (selectedTableIdx >= 0 && selectedTableIdx < _docTables.Count)
                {
                    table = _docTables[selectedTableIdx];
                }
                else
                {
                    string? fallbackText = _pages.Count > 0 ? _pages[_pageIndex] : null;
                    table = DocumentContentBuilder.ExtractBestTableWithNote(
                        _currentPath,
                        _currentKind,
                        _formatCheck.IsChecked == true,
                        _sheetBox.SelectedItem as string,
                        fallbackText,
                        out string? extractNote);
                    if (extractNote != null)
                    {
                        SetStatus(extractNote);
                        return;
                    }
                }
            }

            if (table == null || table.RowCount == 0 || table.ColumnCount == 0)
            {
                SetStatus("표로 변환할 데이터가 없습니다.");
                return;
            }

            bool keepFormat = _formatCheck.IsChecked == true;
            SetStatus("표 보내기 준비 ("
                + (keepFormat ? "원본 서식" : "CAD 표준 표")
                + " · " + SelectedTableScaleLabel() + ")");
            Raise(ClipboardPayload.ForTable(
                table,
                _currentKind,
                _currentPath,
                preserveFormatting: keepFormat,
                tableScale: SelectedTableScale()));
        }

        private void RequestImageStamp()
        {
            if (_currentPath == null)
            {
                SetStatus("문서를 먼저 선택하세요.");
                return;
            }

            try
            {
                RenderedDocImage rendered;
                if (_currentKind == DocKind.Image)
                {
                    rendered = DocStampImageRenderer.LoadExistingImage(_currentPath);
                }
                else
                {
                    string? sheetName = _currentKind == DocKind.Xlsx ? _sheetBox.SelectedItem as string : null;
                    int targetPage = _currentKind == DocKind.Xlsx ? 0 : _pageIndex;
                    rendered = DocStampImageRenderer.RenderToPng(
                        _currentPath,
                        _formatCheck.IsChecked == true,
                        sheetName,
                        targetPage,
                        dpi: 200);
                }

                try
                {
                    Clipboard.SetImage(rendered.Bitmap);
                }
                catch (Exception)
                {
                }

                Raise(ClipboardPayload.ForImage(
                    rendered.ImagePath,
                    rendered.PixelWidth,
                    rendered.PixelHeight,
                    _currentKind,
                    _currentPath));
            }
            catch (Exception ex)
            {
                SetStatus("이미지 렌더링 실패: " + ex.Message);
            }
        }

        private void RequestTextStamp()
        {
            if (_currentPath == null)
            {
                SetStatus("문서를 먼저 선택하세요.");
                return;
            }

            if (_currentKind == DocKind.Image)
            {
                try
                {
                    VectorStampData stamp = DocStampImageRenderer.TraceImageToVectorStamp(
                        _currentPath, targetWidthMm: 60.0, maxGrid: 140);
                    if (stamp.Runs.Count == 0)
                    {
                        SetStatus("CAD 객체로 변환할 도장 윤곽이 없습니다.");
                        return;
                    }

                    Raise(ClipboardPayload.ForVectorStamp(stamp, _currentKind, _currentPath));
                }
                catch (Exception ex)
                {
                    SetStatus("도장 CAD 변환 실패: " + ex.Message);
                }

                return;
            }

            string text = _currentKind == DocKind.Xlsx
                ? (_table != null ? PreviewTable(_table) : string.Empty)
                : (_pages.Count > 0 ? _pages[_pageIndex] : string.Empty);

            if (string.IsNullOrWhiteSpace(text))
            {
                SetStatus("보낼 텍스트가 없습니다.");
                return;
            }

            double scale = SelectedTableScale();
            SetStatus("텍스트 보내기 준비 (" + SelectedTableScaleLabel() + ")");
            Raise(ClipboardPayload.ForText(text, _currentKind, _currentPath, scale));
        }

        private void Raise(StampPayload payload)
        {
            EventHandler<StampPayload>? handler = StampRequested;
            if (handler == null)
            {
                SetStatus("호스트 연결 없음 — CAD 명령으로 팔레트를 열어 주세요.");
                return;
            }

            if (!ApplyInsertionPoint(payload)) return;
            handler(this, payload);
        }

                private bool ApplyInsertionPoint(StampPayload payload)
        {
            if (payload == null || _insXBox == null || _insYBox == null) return true;

            var status = InsertionPointInput.Evaluate(_insXBox.Text, _insYBox.Text, out double x, out double y);
            if (status == InsertionPointInputStatus.Empty) return true;
            if (status != InsertionPointInputStatus.Valid)
            {
                SetStatus(InsertionPointInput.Describe(status, _insXBox.Text, _insYBox.Text));
                return false;
            }

            payload.InsertionX = x;
            payload.InsertionY = y;
            return true;
        }

                private void UpdatePreviewMaxHeight()
        {
            if (_previewBorder == null) return;

            double hostDip = GetVisibleHostHeightDip();
            double topH = _topStack != null && _topStack.ActualHeight > 10 ? _topStack.ActualHeight : 272.0;
            double botH = _bottomPanel != null && _bottomPanel.ActualHeight > 10 ? _bottomPanel.ActualHeight : 110.0;
            double clamped = Math.Max(72.0, hostDip - topH - botH - 26.0);
            _previewBorder.MaxHeight = clamped;
            _viewer.MaxHeight = Math.Max(60.0, clamped - 10.0);
        }

                private double GetVisibleHostHeightDip()
        {
            double best = Math.Max(360.0, SystemParameters.WorkArea.Height - 260.0);

            if (PresentationSource.FromVisual(this) is HwndSource src && src.Handle != IntPtr.Zero)
            {
                double scaleY = src.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
                if (scaleY <= 0) scaleY = 1.0;

                IntPtr cur = src.Handle;
                for (int i = 0; i < 4 && cur != IntPtr.Zero; i++)
                {
                    if (GetClientRect(cur, out RECT rc))
                    {
                        double hDip = (rc.Bottom - rc.Top) * scaleY;
                        if (hDip >= 260.0)
                        {
                            best = Math.Min(best, hDip);
                        }
                    }

                    cur = GetParent(cur);
                }
            }

            return best;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);
    }
}
