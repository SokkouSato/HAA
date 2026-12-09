using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.Views;

public sealed class AnnouncementSectionItem : ObservableObject
{
    private bool _isNew;

    public string Title { get; }
    public string MarkdownBody { get; }

    public bool IsNew
    {
        get => _isNew;
        set => SetProperty(ref _isNew, value);
    }

    public AnnouncementSectionItem(AnnouncementSection section, bool showNewIndicator)
    {
        Title = section.Title;
        MarkdownBody = section.MarkdownBody;
        _isNew = showNewIndicator && section.IsNew;
    }
}

public partial class AnnouncementWindow : HandyControl.Controls.Window
{
    private static readonly Regex InlineTokenRegex = new(
        @"(\*\*(.+?)\*\*|`([^`]+)`|\[([^\]]+)\]\((https?://[^\s\)]+)\))",
        RegexOptions.Compiled);

    private readonly ObservableCollection<AnnouncementSectionItem> _sectionItems = [];
    private readonly bool _requireScrollToBottom;
    private bool _hasScrolledToBottom;
    private bool _layoutReady;

    public bool DoNotShowAgain => DoNotShowCheckBox.IsChecked == true;
    public bool HasScrolledToBottom => _hasScrolledToBottom;

    public AnnouncementWindow(AnnouncementDocument document, bool requireScrollToBottom = true, bool initialChecked = false)
    {
        InitializeComponent();
        _requireScrollToBottom = requireScrollToBottom;

        // If already dismissed before, don't show unread red dots on manual reopen.
        var showNewDots = !initialChecked;
        foreach (var sec in document.Sections)
            _sectionItems.Add(new AnnouncementSectionItem(sec, showNewDots));

        if (!requireScrollToBottom)
        {
            UnlockConfirmation(initialChecked);
        }
        else
        {
            DoNotShowCheckBox.IsChecked = false;
            DoNotShowCheckBox.IsEnabled = false;
            ConfirmButton.IsEnabled = false;
        }

        // Adapt bottom fade gradient to current surface color (Light or Dark)
        if (TryFindResource("HaaSurfaceBrush") is SolidColorBrush surface)
        {
            var c = surface.Color;
            BottomFadeOverlay.Background = new LinearGradientBrush(
                Color.FromArgb(0, c.R, c.G, c.B),
                Color.FromArgb(230, c.R, c.G, c.B),
                new Point(0, 0),
                new Point(0, 1));
        }

        SectionListBox.ItemsSource = _sectionItems;
        if (_sectionItems.Count > 0)
            SectionListBox.SelectedIndex = 0;

        ContentRendered += (_, _) =>
        {
            _layoutReady = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, CheckInitialFitIfNoScroll);
        };
    }

    private void OnSectionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SectionListBox.SelectedItem is not AnnouncementSectionItem item)
            return;

        // Viewing a specific section clears its unread indicator immediately (MAA behavior).
        if (SectionListBox.SelectedIndex > 0 && item.IsNew)
        {
            item.IsNew = false;
            SyncAllAnnouncementsNewDot();
        }

        RenderMarkdown(item.MarkdownBody);
        ContentScrollViewer.ScrollToTop();
        Dispatcher.BeginInvoke(DispatcherPriority.Render, UpdateFadeOverlayOnly);
    }

    private void SyncAllAnnouncementsNewDot()
    {
        if (_sectionItems.Count <= 1) return;
        _sectionItems[0].IsNew = _sectionItems.Skip(1).Any(s => s.IsNew);
    }

    private void ClearAllNewDots()
    {
        foreach (var item in _sectionItems)
            item.IsNew = false;
    }

    private void OnContentScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_layoutReady || e.ViewportHeight <= 10 || e.ExtentHeight <= 10)
            return;

        var scrollable = e.ExtentHeight - e.ViewportHeight;
        var atBottom = scrollable > 4 && (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 10);
        BottomFadeOverlay.Visibility = (scrollable <= 4 || atBottom) ? Visibility.Collapsed : Visibility.Visible;

        if (atBottom && SectionListBox.SelectedIndex == 0)
        {
            ClearAllNewDots();
            UnlockConfirmation(keepCheckState: true);
        }
    }

    private void CheckInitialFitIfNoScroll()
    {
        if (!_layoutReady || !IsLoaded) return;
        UpdateFadeOverlayOnly();

        // Only unlock automatically when the ENTIRE announcement genuinely fits on one screen without scrolling.
        if (SectionListBox.SelectedIndex == 0
            && ContentScrollViewer.ViewportHeight > 50
            && ContentScrollViewer.ExtentHeight > 20
            && ContentScrollViewer.ScrollableHeight <= 4)
        {
            ClearAllNewDots();
            UnlockConfirmation(keepCheckState: true);
        }
    }

    private void UpdateFadeOverlayOnly()
    {
        if (!IsLoaded) return;
        var scrollable = ContentScrollViewer.ScrollableHeight;
        var atBottom = scrollable <= 4
                    || ContentScrollViewer.VerticalOffset + ContentScrollViewer.ViewportHeight >= ContentScrollViewer.ExtentHeight - 10;
        BottomFadeOverlay.Visibility = atBottom ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UnlockConfirmation(bool initialChecked = false, bool keepCheckState = false)
    {
        _hasScrolledToBottom = true;
        DoNotShowCheckBox.IsEnabled = true;
        if (!keepCheckState)
            DoNotShowCheckBox.IsChecked = initialChecked;
        ConfirmButton.IsEnabled = true;
        ScrollHintText.Visibility = Visibility.Collapsed;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_requireScrollToBottom && !_hasScrolledToBottom)
            return;

        ClearAllNewDots();
        DialogResult = true;
        Close();
    }

    private void RenderMarkdown(string markdown)
    {
        MarkdownHost.Children.Clear();
        var primaryBrush = TryFindResource("HaaTextPrimaryBrush") as Brush ?? Brushes.Black;
        var secondaryBrush = TryFindResource("HaaTextSecondaryBrush") as Brush ?? Brushes.Gray;
        var accentBrush = TryFindResource("HaaAccentBrush") as Brush ?? Brushes.DarkOrange;
        var borderBrush = TryFindResource("HaaBorderBrush") as Brush ?? Brushes.LightGray;
        var subtleBg = TryFindResource("HaaSubtleSurfaceBrush") as Brush ?? Brushes.WhiteSmoke;
        var isDark = TryFindResource("HaaSurfaceBrush") is SolidColorBrush sb && sb.Color.R < 80;
        var linkBrush = new SolidColorBrush(isDark ? Color.FromRgb(0x60, 0xA5, 0xFA) : Color.FromRgb(0x25, 0x63, 0xEB));
        linkBrush.Freeze();

        var lines = (markdown ?? "").Replace("\r\n", "\n").Split('\n');
        var paragraphBuffer = new List<string>();

        void FlushParagraph()
        {
            if (paragraphBuffer.Count == 0) return;
            var tb = CreateFormattedTextBlock(string.Join("\n", paragraphBuffer), primaryBrush, linkBrush, subtleBg);
            tb.Margin = new Thickness(0, 0, 0, 8);
            MarkdownHost.Children.Add(tb);
            paragraphBuffer.Clear();
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
            {
                FlushParagraph();
                continue;
            }

            if (line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("***", StringComparison.Ordinal))
            {
                FlushParagraph();
                MarkdownHost.Children.Add(new Border
                {
                    Height = 1,
                    Background = borderBrush,
                    Margin = new Thickness(0, 8, 0, 12)
                });
                continue;
            }

            if (line.StartsWith("#### ", StringComparison.Ordinal))
            {
                FlushParagraph();
                var text = line[5..].Trim();
                var sub = CreateFormattedTextBlock(text, primaryBrush, linkBrush, subtleBg);
                sub.FontSize = 13;
                sub.FontWeight = FontWeights.SemiBold;
                sub.Margin = new Thickness(0, 8, 0, 3);
                MarkdownHost.Children.Add(sub);
                continue;
            }

            if (line.StartsWith("### ", StringComparison.Ordinal) || line.StartsWith("## ", StringComparison.Ordinal) || line.StartsWith("# ", StringComparison.Ordinal))
            {
                FlushParagraph();
                var text = line.TrimStart('#', ' ');
                var isFirst = MarkdownHost.Children.Count == 0;
                if (!isFirst)
                {
                    MarkdownHost.Children.Add(new Border
                    {
                        Height = 1,
                        Background = borderBrush,
                        Margin = new Thickness(0, 10, 0, 12)
                    });
                }
                var heading = new TextBlock
                {
                    Text = text,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = primaryBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                MarkdownHost.Children.Add(heading);
                continue;
            }

            if (line.StartsWith("> ", StringComparison.Ordinal))
            {
                FlushParagraph();
                var quoteText = line[2..].Trim();
                var quoteBorder = new Border
                {
                    Background = subtleBg,
                    BorderBrush = accentBrush,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    CornerRadius = new CornerRadius(0, 4, 4, 0),
                    Padding = new Thickness(12, 7, 12, 7),
                    Margin = new Thickness(0, 2, 0, 8),
                    Child = CreateFormattedTextBlock(quoteText, secondaryBrush, linkBrush, subtleBg)
                };
                MarkdownHost.Children.Add(quoteBorder);
                continue;
            }

            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            {
                FlushParagraph();
                var itemGrid = new Grid { Margin = new Thickness(4, 0, 0, 6) };
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var marker = new Border
                {
                    Width = 4,
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = primaryBrush,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(2, 8, 0, 0)
                };
                Grid.SetColumn(marker, 0);
                itemGrid.Children.Add(marker);

                var itemTb = CreateFormattedTextBlock(line[2..].Trim(), primaryBrush, linkBrush, subtleBg);
                Grid.SetColumn(itemTb, 1);
                itemGrid.Children.Add(itemTb);
                MarkdownHost.Children.Add(itemGrid);
                continue;
            }

            var numMatch = Regex.Match(line, @"^(\d+)\.\s+(.*)$");
            if (numMatch.Success)
            {
                FlushParagraph();
                var itemGrid = new Grid { Margin = new Thickness(2, 0, 0, 6) };
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var numTb = new TextBlock
                {
                    Text = $"{numMatch.Groups[1].Value}.",
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = primaryBrush,
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetColumn(numTb, 0);
                itemGrid.Children.Add(numTb);

                var itemTb = CreateFormattedTextBlock(numMatch.Groups[2].Value.Trim(), primaryBrush, linkBrush, subtleBg);
                Grid.SetColumn(itemTb, 1);
                itemGrid.Children.Add(itemTb);
                MarkdownHost.Children.Add(itemGrid);
                continue;
            }

            paragraphBuffer.Add(line.Trim());
        }

        FlushParagraph();
    }

    private static TextBlock CreateFormattedTextBlock(string text, Brush foreground, Brush linkBrush, Brush codeBg)
    {
        var tb = new TextBlock
        {
            FontSize = 13,
            LineHeight = 21,
            Foreground = foreground,
            TextWrapping = TextWrapping.Wrap
        };

        int lastIdx = 0;
        foreach (Match m in InlineTokenRegex.Matches(text))
        {
            if (m.Index > lastIdx)
                tb.Inlines.Add(new Run(text[lastIdx..m.Index]));

            if (m.Groups[2].Success)
            {
                tb.Inlines.Add(new Run(m.Groups[2].Value) { FontWeight = FontWeights.SemiBold });
            }
            else if (m.Groups[3].Success)
            {
                tb.Inlines.Add(new Run($" {m.Groups[3].Value} ")
                {
                    FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                    Background = codeBg,
                    Foreground = foreground
                });
            }
            else if (m.Groups[4].Success && m.Groups[5].Success)
            {
                var url = m.Groups[5].Value;
                var link = new Hyperlink(new Run(m.Groups[4].Value))
                {
                    Foreground = linkBrush,
                    TextDecorations = null,
                    NavigateUri = new Uri(url, UriKind.Absolute),
                    ToolTip = url
                };
                link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
                link.MouseLeave += (_, _) => link.TextDecorations = null;
                link.Click += (_, _) =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                    }
                    catch { }
                };
                tb.Inlines.Add(link);
            }

            lastIdx = m.Index + m.Length;
        }

        if (lastIdx < text.Length)
            tb.Inlines.Add(new Run(text[lastIdx..]));

        return tb;
    }
}
