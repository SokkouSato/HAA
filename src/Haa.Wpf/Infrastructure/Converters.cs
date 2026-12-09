using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Haa.Core.Maa;
using Haa.Core.Runner;

namespace Haa.Wpf.Infrastructure;

public static class BitmapHelper
{
    private static readonly ConcurrentDictionary<string, BitmapSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetCachedIcon(string? path, int decodeWidth, out BitmapSource? bitmap)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            bitmap = null;
            return true;
        }
        return IconCache.TryGetValue($"{path}|{decodeWidth}", out bitmap);
    }

    public static BitmapSource? LoadFrozenIcon(string? path, int decodeWidth = 128)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var key = $"{path}|{decodeWidth}";
        return IconCache.GetOrAdd(key, _ =>
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                if (decodeWidth > 0)
                    img.DecodePixelWidth = decodeWidth;
                img.StreamSource = fs;
                img.EndInit();
                img.Freeze();
                return img;
            }
            catch
            {
                return null;
            }
        });
    }

    /// <summary>加载透明底图标并把所有不透明像素改为黑色（保留 alpha）。</summary>
    public static BitmapSource? LoadFrozenBlackIcon(string? path, int decodeWidth = 128)
    {
        var src = LoadFrozenIcon(path, decodeWidth);
        if (src is null) return null;
        var key = $"black|{path}|{decodeWidth}";
        return IconCache.GetOrAdd(key, _ =>
        {
            try
            {
                var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
                int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
                var px = new byte[stride * h];
                bgra.CopyPixels(px, stride, 0);
                for (int i = 0; i < px.Length; i += 4) { px[i] = 0; px[i + 1] = 0; px[i + 2] = 0; }
                var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
                bmp.Freeze();
                return bmp;
            }
            catch { return src; }
        });
    }

    public static BitmapSource? ToFrozenBitmapSource(MaaImageFrame? frame)
    {
        if (frame is null || frame.Width <= 0 || frame.Height <= 0 || frame.RawBgrData.Length == 0)
            return null;

        var format = frame.Channels == 4 ? PixelFormats.Bgra32 : PixelFormats.Bgr24;
        var stride = frame.Width * frame.Channels;
        var bmp = BitmapSource.Create(frame.Width, frame.Height, 96, 96, format, null, frame.RawBgrData, stride);
        bmp.Freeze();
        return bmp;
    }

    public static byte[]? EncodeHighResJpeg(MaaImageFrame? frame, int quality = 92)
    {
        var bmp = ToFrozenBitmapSource(frame);
        if (bmp is null) return null;

        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 60, 100) };
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public static BitmapSource? DecodeFrozenImage(byte[]? encoded)
    {
        if (encoded is null || encoded.Length == 0)
            return null;

        using var ms = new MemoryStream(encoded, writable: false);
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();
        return img;
    }
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasVal = value is not null;
        if (Invert) hasVal = !hasVal;
        return hasVal ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public bool UseHidden { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : (UseHidden ? Visibility.Hidden : Visibility.Collapsed);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

public sealed class NonEmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => !string.IsNullOrWhiteSpace(value as string) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class EqualToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var eq = string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);
        return eq ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class EnumToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not null && parameter is not null &&
           string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is not null)
        {
            var enumType = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (enumType.IsEnum)
                return Enum.Parse(enumType, parameter.ToString()!, ignoreCase: true);
        }
        return Binding.DoNothing;
    }
}

public sealed class TaskStateToBrushConverter : IValueConverter
{
    private static readonly Brush PendingBrush = CreateFrozen("#8C8C8C");
    private static readonly Brush RunningBrush = CreateFrozen("#F0A020");
    private static readonly Brush SucceededBrush = CreateFrozen("#2E9E5B");
    private static readonly Brush FailedBrush = CreateFrozen("#D93025");
    private static readonly Brush StoppedBrush = CreateFrozen("#C77C1A");
    private static readonly Brush SkippedBrush = CreateFrozen("#B0B0B0");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is TaskRunState state
            ? state switch
            {
                TaskRunState.Running => RunningBrush,
                TaskRunState.Succeeded => SucceededBrush,
                TaskRunState.Failed => FailedBrush,
                TaskRunState.Stopped => StoppedBrush,
                TaskRunState.Skipped => SkippedBrush,
                _ => PendingBrush
            }
            : PendingBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class LogLevelToBrushConverter : IValueConverter
{
    private static readonly Brush InfoFallback = CreateFrozen("#1F2329");
    private static readonly Brush DebugFallback = CreateFrozen("#787878");
    private static readonly Brush SuccessFallback = CreateFrozen("#1E8E3E");
    private static readonly Brush WarnFallback = CreateFrozen("#B26A00");
    private static readonly Brush ErrorFallback = CreateFrozen("#D93025");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not LogLevel level)
            return Resolve("HaaLogInfoBrush", InfoFallback);

        return level switch
        {
            LogLevel.Debug => Resolve("HaaLogDebugBrush", DebugFallback),
            LogLevel.Success => Resolve("HaaLogSuccessBrush", SuccessFallback),
            LogLevel.Warning => Resolve("HaaLogWarningBrush", WarnFallback),
            LogLevel.Error => Resolve("HaaLogErrorBrush", ErrorFallback),
            _ => Resolve("HaaLogInfoBrush", InfoFallback)
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;

    private static Brush Resolve(string key, Brush fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? fallback;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
