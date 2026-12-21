using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Haa.Wpf.ViewModels.Tools;

public sealed record HeartpickBoardImageRow(
    int Rank,
    string Name,
    string ScoreText,
    string RangeText,
    string Badge,
    BitmapSource? Icon);

/// <summary>
/// Renders the ranking board into a PNG image using pure WPF drawing primitives
/// (DrawingVisual + RenderTargetBitmap + PngBitmapEncoder) on a dedicated STA thread.
/// </summary>
public static class HeartpickBoardImageRenderer
{
    private const double ColumnWidth = 560;
    private const double ColumnGap = 32;
    private const double Margin = 32;
    private const double TitleHeight = 64;
    private const double HeaderHeight = 30;
    private const double RowHeight = 52;
    private const double IconSize = 38;
    private const int MaxRowsPerColumn = 60;
    private const double MaxPixelBudget = 60_000_000;

    public static Task<byte[]> RenderPngAsync(string title, IReadOnlyList<HeartpickBoardImageRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(RenderPng(title, rows));
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "HeartpickBoardImageRenderer"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    public static byte[] RenderPng(string title, IReadOnlyList<HeartpickBoardImageRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        int columns = Math.Max(1, (rows.Count + MaxRowsPerColumn - 1) / MaxRowsPerColumn);
        int perColumn = Math.Max(1, (rows.Count + columns - 1) / columns);
        double width = Margin * 2 + columns * ColumnWidth + (columns - 1) * ColumnGap;
        double height = Margin * 2 + TitleHeight + HeaderHeight + perColumn * RowHeight;

        var surface = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
        var primary = Frozen(new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x29)));
        var secondary = Frozen(new SolidColorBrush(Color.FromRgb(0x64, 0x6A, 0x73)));
        var accent = Frozen(new SolidColorBrush(Color.FromRgb(0xF0, 0xA0, 0x20)));
        var accentSoft = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xE6)));
        var border = Frozen(new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)));
        var borderPen = Frozen(new Pen(border, 1));
        var typeface = new Typeface(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var boldFace = new Typeface(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(surface, null, new Rect(0, 0, width, height));
            dc.DrawText(Text(title, boldFace, 24, primary, ColumnWidth * columns), new Point(Margin, Margin));

            for (int col = 0; col < columns; col++)
            {
                double left = Margin + col * (ColumnWidth + ColumnGap);
                double top = Margin + TitleHeight;

                dc.DrawText(Text("名次", typeface, 13, secondary), new Point(left + 4, top + 5));
                dc.DrawText(Text("角色", typeface, 13, secondary), new Point(left + 112, top + 5));
                var scoreHeader = Text("拟合分", typeface, 13, secondary);
                dc.DrawText(scoreHeader, new Point(left + ColumnWidth - 120 - scoreHeader.Width, top + 5));
                var rangeHeader = Text("名次区间", typeface, 13, secondary);
                dc.DrawText(rangeHeader, new Point(left + ColumnWidth - 4 - rangeHeader.Width, top + 5));
                dc.DrawLine(borderPen, new Point(left, top + HeaderHeight), new Point(left + ColumnWidth, top + HeaderHeight));

                for (int i = 0; i < perColumn; i++)
                {
                    int index = col * perColumn + i;
                    if (index >= rows.Count)
                        break;

                    var row = rows[index];
                    double y = top + HeaderHeight + i * RowHeight;
                    double centerY = y + RowHeight / 2;

                    var rankBrush = row.Rank <= 3 ? accent : secondary;
                    var rank = Text($"#{row.Rank}", boldFace, 15, rankBrush);
                    dc.DrawText(rank, new Point(left + 4, centerY - rank.Height / 2));

                    var iconRect = new Rect(left + 60, centerY - IconSize / 2, IconSize, IconSize);
                    DrawIcon(dc, row, iconRect, accentSoft, accent, boldFace, borderPen);

                    var name = Text(row.Name, typeface, 15, primary, ColumnWidth - 112 - 190);
                    dc.DrawText(name, new Point(left + 112, centerY - name.Height / 2));

                    var score = Text(row.ScoreText, typeface, 15, primary);
                    dc.DrawText(score, new Point(left + ColumnWidth - 120 - score.Width, centerY - score.Height / 2));
                    var range = Text(row.RangeText, typeface, 15, secondary);
                    dc.DrawText(range, new Point(left + ColumnWidth - 4 - range.Width, centerY - range.Height / 2));

                    dc.DrawLine(borderPen, new Point(left, y + RowHeight), new Point(left + ColumnWidth, y + RowHeight));
                }
            }
        }

        double scale = width * height * 4 > MaxPixelBudget ? 1.0 : 2.0;
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * scale),
            (int)Math.Ceiling(height * scale),
            96 * scale,
            96 * scale,
            PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void DrawIcon(
        DrawingContext dc,
        HeartpickBoardImageRow row,
        Rect rect,
        Brush badgeBackground,
        Brush badgeForeground,
        Typeface face,
        Pen borderPen)
    {
        var clip = new RectangleGeometry(rect, 6, 6);
        clip.Freeze();

        if (row.Icon is { } icon)
        {
            dc.PushClip(clip);
            dc.DrawImage(icon, rect);
            dc.Pop();
        }
        else
        {
            dc.DrawRoundedRectangle(badgeBackground, null, rect, 6, 6);
            var badge = Text(row.Badge, face, 13, badgeForeground);
            dc.DrawText(badge, new Point(rect.X + (rect.Width - badge.Width) / 2, rect.Y + (rect.Height - badge.Height) / 2));
        }

        dc.DrawRoundedRectangle(null, borderPen, rect, 6, 6);
    }

    private static FormattedText Text(string text, Typeface face, double size, Brush brush, double maxWidth = double.PositiveInfinity)
    {
        var formatted = new FormattedText(
            text ?? "",
            CultureInfo.GetCultureInfo("zh-CN"),
            FlowDirection.LeftToRight,
            face,
            size,
            brush,
            1.0);
        if (!double.IsPositiveInfinity(maxWidth))
        {
            formatted.MaxTextWidth = maxWidth;
            formatted.MaxLineCount = 1;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
        }
        return formatted;
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
