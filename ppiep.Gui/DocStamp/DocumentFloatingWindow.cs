using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using DocStamp.Core;
using ppiep.Gui;

namespace DocStamp.Gui
{
        public sealed class DocumentFloatingWindow : Window
    {
        private readonly HostColors _colors;
        private readonly FlowDocumentScrollViewer _viewer;
        private readonly TextBlock _header;
        private readonly TextBlock _status;
        private readonly ComboBox _pageBox;
        private readonly CheckBox _topmost;
        private readonly Button _stampText;

        private DocumentContent? _content;
        private string? _path;
        private bool _preserveFormatting = true;
        private double _scale = 1.0;
        private int _page;
        private List<KeyValuePair<string, List<RichBlock>>> _pages = new List<KeyValuePair<string, List<RichBlock>>>();

        public event EventHandler<StampPayload>? StampRequested;

        public DocumentFloatingWindow(bool darkUi = false)
        {
            _colors = HostTheme.Apply(this, darkUi);
            Title = "독스탬프 (DOCStamp) · 원본";
            Width = 820;
            Height = 720;
            MinWidth = 520;
            MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI, Malgun Gothic");

            SolidColorBrush hoverBrush = HostTheme.Brush(_colors.Hover);
            SolidColorBrush pressBrush = HostTheme.Brush(_colors.Pressed);
            SolidColorBrush selectedBrush = HostTheme.Brush(darkUi ? "#263852" : "#EBF2FD");
            Style secBtnStyle = DocPaletteControl.CreateButtonStyle(_colors, darkUi, hoverBrush, pressBrush, primary: false, cornerRadius: 4);
            Style priBtnStyle = DocPaletteControl.CreateButtonStyle(_colors, darkUi, hoverBrush, pressBrush, primary: true, cornerRadius: 4);
            Style comboStyle = DocPaletteControl.CreateComboBoxStyle(_colors, hoverBrush);
            Style comboItemStyle = DocPaletteControl.CreateComboBoxItemStyle(_colors, hoverBrush, selectedBrush);

            var root = new DockPanel { Margin = new Thickness(6) };

            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 4, 4, 8) };
            _header = new TextBlock
            {
                Text = "문서를 선택하세요",
                Foreground = _colors.TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
                FontWeight = FontWeights.SemiBold,
            };
            bar.Children.Add(_header);

            bar.Children.Add(new TextBlock { Text = "페이지", Foreground = _colors.SubTextBrush, VerticalAlignment = VerticalAlignment.Center });
            _pageBox = new ComboBox { Width = 88, Height = 26, Margin = new Thickness(6, 0, 8, 0), Style = comboStyle, ItemContainerStyle = comboItemStyle };
            _pageBox.SelectionChanged += (s, e) => { _page = Math.Max(0, _pageBox.SelectedIndex); Render(); };
            bar.Children.Add(_pageBox);

            var zoomOut = new Button { Content = "A-", Width = 34, Height = 26, Margin = new Thickness(0, 0, 2, 0), Padding = new Thickness(4, 2, 4, 2), Style = secBtnStyle };
            zoomOut.Click += (s, e) => SetScale(_scale - 0.15);
            bar.Children.Add(zoomOut);
            var zoomIn = new Button { Content = "A+", Width = 34, Height = 26, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(4, 2, 4, 2), Style = secBtnStyle };
            zoomIn.Click += (s, e) => SetScale(_scale + 0.15);
            bar.Children.Add(zoomIn);

            _topmost = new CheckBox
            {
                Content = "항상 위",
                Foreground = _colors.TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
            };
            _topmost.Checked += (s, e) => Topmost = true;
            _topmost.Unchecked += (s, e) => Topmost = false;
            bar.Children.Add(_topmost);

            _stampText = new Button
            {
                Content = "현재 페이지 CAD로",
                Height = 26,
                Padding = new Thickness(10, 3, 10, 3),
                Style = priBtnStyle,
                FontWeight = FontWeights.SemiBold,
            };
            _stampText.Click += (s, e) => RaiseStamp();
            bar.Children.Add(_stampText);

            DockPanel.SetDock(bar, Dock.Top);
            root.Children.Add(bar);

            _status = new TextBlock
            {
                Text = string.Empty,
                Foreground = _colors.SubTextBrush,
                Margin = new Thickness(4, 6, 4, 2),
                TextWrapping = TextWrapping.Wrap,
            };
            DockPanel.SetDock(_status, Dock.Bottom);
            root.Children.Add(_status);

            _viewer = new FlowDocumentScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = darkUi ? new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF2)) : Brushes.White,
                Margin = new Thickness(0),
            };
            var viewerBorder = new Border
            {
                BorderBrush = _colors.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Child = _viewer,
            };
            root.Children.Add(viewerBorder);

            Content = root;
        }

                public void LoadDocument(string path, bool preserveFormatting)
        {
            _path = path;
            _preserveFormatting = preserveFormatting;
            _content = DocumentContentBuilder.Build(path, preserveFormatting);

            _header.Text = Path.GetFileName(path);
            Title = "독스탬프 (DOCStamp) — " + Path.GetFileName(path);

            BuildPages();
            Render();

            if (!IsVisible)
            {
                Show();
            }
            else
            {
                Activate();
            }
        }

        public void SetStatus(string message)
        {
            _status.Text = message;
        }

        private void BuildPages()
        {
            _pages = new List<KeyValuePair<string, List<RichBlock>>>();
            if (_content == null)
            {
                return;
            }

            var all = new List<RichBlock>(_content.Blocks);
            _pages.Add(new KeyValuePair<string, List<RichBlock>>("원본", all));

            _pageBox.Items.Clear();
            foreach (KeyValuePair<string, List<RichBlock>> page in _pages)
            {
                _pageBox.Items.Add(page.Key);
            }

            if (_pageBox.Items.Count > 0)
            {
                _pageBox.SelectedIndex = 0;
            }

            _page = 0;
        }

        private void SetScale(double scale)
        {
            _scale = Math.Max(0.6, Math.Min(2.5, scale));
            Render();
        }

        private void Render()
        {
            if (_content == null || _pages.Count == 0)
            {
                _viewer.Document = new FlowDocument(new Paragraph(new Run("문서가 없습니다.")));
                return;
            }

            if (_content.Kind == DocKind.Image && !string.IsNullOrWhiteSpace(_path) && File.Exists(_path))
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(_path, UriKind.Absolute);
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();

                var img = new System.Windows.Controls.Image
                {
                    Source = bmp,
                    Stretch = Stretch.Uniform,
                    MaxWidth = Math.Max(220, 320 * _scale),
                    MaxHeight = Math.Max(220, 320 * _scale),
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                var frame = new Border
                {
                    Background = Brushes.White,
                    Padding = new Thickness(12),
                    CornerRadius = new CornerRadius(6),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = img,
                };
                var doc = new FlowDocument(new BlockUIContainer(frame))
                {
                    PagePadding = new Thickness(24),
                };
                _viewer.Document = doc;
                _status.Text = DocumentLoader.Describe(_content.Kind)
                               + $" · {bmp.PixelWidth}×{bmp.PixelHeight}px · 확대 {(int)Math.Round(_scale * 100)}%";
                return;
            }

            List<RichBlock> blocks = _pages[Math.Min(_page, _pages.Count - 1)].Value;
            _viewer.Document = BuildFlowDocument(blocks);

            string note = _content.Note ?? string.Empty;
            string kind = DocumentLoader.Describe(_content.Kind);
            _status.Text = kind + " · " + (_content.Formatted ? "서식 포함" : "텍스트") + " · "
                           + _content.ParagraphCount + "문단 · 표 " + _content.TableCount + "개 · 확대 "
                           + (int)Math.Round(_scale * 100) + "%"
                           + (string.IsNullOrEmpty(note) ? string.Empty : " · " + note);
        }

        private FlowDocument BuildFlowDocument(List<RichBlock> blocks)
        {
            var doc = new FlowDocument
            {
                PagePadding = new Thickness(22),
                FontFamily = new FontFamily("Malgun Gothic, Segoe UI"),
                FontSize = 13 * _scale,
                Foreground = Brushes.Black,
            };

            foreach (RichBlock block in blocks)
            {
                if (block is RichParaBlock pb)
                {
                    var para = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
                    switch (pb.Paragraph.Align)
                    {
                        case 1: para.TextAlignment = TextAlignment.Left; break;
                        case 2: para.TextAlignment = TextAlignment.Right; break;
                        case 3: para.TextAlignment = TextAlignment.Center; break;
                        case 4: para.TextAlignment = TextAlignment.Justify; break;
                        default: para.TextAlignment = TextAlignment.Justify; break;
                    }

                    foreach (RichRun r in pb.Paragraph.Runs)
                    {
                        var run = new Run(r.Text ?? string.Empty);
                        if (r.Bold)
                        {
                            run.FontWeight = FontWeights.Bold;
                        }

                        if (r.Italic)
                        {
                            run.FontStyle = FontStyles.Italic;
                        }

                        if (r.Underline)
                        {
                            run.TextDecorations = TextDecorations.Underline;
                        }

                        if (r.FontSizePt > 0)
                        {
                            run.FontSize = Math.Max(7, r.FontSizePt * 1.333 * _scale);
                        }

                        if (!string.IsNullOrEmpty(r.ColorHex) && r.ColorHex != "#000000")
                        {
                            try
                            {
                                var brush = new BrushConverter().ConvertFromString(r.ColorHex) as Brush;
                                if (brush != null)
                                {
                                    run.Foreground = brush;
                                }
                            }
                            catch (FormatException)
                            {
                            }
                        }

                        para.Inlines.Add(run);
                    }

                    doc.Blocks.Add(para);
                }
                else if (block is RichTableBlock tb)
                {
                    doc.Blocks.Add(BuildTable(tb.Table));
                    doc.Blocks.Add(new Paragraph { Margin = new Thickness(0, 0, 0, 6) });
                }
            }

            return doc;
        }

        private Table BuildTable(RichTable source)
        {
            var table = new Table
            {
                CellSpacing = 0,
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(0.6),
                Margin = new Thickness(0, 4, 0, 4),
            };

            int cols = Math.Max(1, source.Columns);
            for (int c = 0; c < cols; c++)
            {
                table.Columns.Add(new TableColumn());
            }

            var group = new TableRowGroup();
            foreach (List<string> row in source.Rows)
            {
                var tr = new TableRow();
                foreach (string cell in row)
                {
                    var paragraph = new Paragraph(new Run(cell ?? string.Empty))
                    {
                        Margin = new Thickness(0),
                        FontSize = 12 * _scale,
                    };
                    tr.Cells.Add(new TableCell(paragraph)
                    {
                        BorderBrush = Brushes.Gray,
                        BorderThickness = new Thickness(0.6),
                        Padding = new Thickness(5, 2, 5, 2),
                    });
                }

                group.Rows.Add(tr);
            }

            table.RowGroups.Add(group);
            return table;
        }

        private void RaiseStamp()
        {
            if (_content == null || _path == null)
            {
                return;
            }

            if (_content.Kind == DocKind.Image)
            {
                VectorStampData stamp = DocStampImageRenderer.TraceImageToVectorStamp(_path, targetWidthMm: 60.0, maxGrid: 140);
                if (stamp.Runs.Count == 0)
                {
                    SetStatus("CAD 객체로 변환할 도장 윤곽이 없습니다.");
                    return;
                }

                StampRequested?.Invoke(this, ClipboardPayload.ForVectorStamp(stamp, _content.Kind, _path));
                SetStatus("도장 CAD 객체를 전송했습니다.");
                return;
            }

            string pageText = _content.Blocks.Count > 0 ? CollectText() : string.Empty;
            if (_content.Kind == DocKind.Xlsx || _content.TableCount > 0)
            {
                TableData? table = DocumentContentBuilder.ExtractBestTableWithNote(
                    _path, _content.Kind, _preserveFormatting, null, pageText, out string? extractNote);
                if (table != null && table.RowCount > 0)
                {
                    StampRequested?.Invoke(this, ClipboardPayload.ForTable(table, _content.Kind, _path));
                    SetStatus("표를 CAD로 전송했습니다.");
                    return;
                }

                if (!string.IsNullOrWhiteSpace(extractNote))
                {
                    SetStatus(extractNote!);
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(pageText))
            {
                SetStatus("보낼 내용이 없습니다.");
                return;
            }

            StampRequested?.Invoke(this, ClipboardPayload.ForText(pageText, _content.Kind, _path));
            SetStatus("텍스트를 CAD로 전송했습니다.");
        }

        private string CollectText()
        {
            var sb = new System.Text.StringBuilder();
            if (_content == null)
            {
                return string.Empty;
            }

            foreach (RichBlock block in _content.Blocks)
            {
                if (block is RichParaBlock pb)
                {
                    sb.Append(pb.Paragraph.Text).Append('\n');
                }
            }

            return sb.ToString();
        }
    }
}