using System.Globalization;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace MiruPlay.Windows.Converters;

public sealed class PosterImageConverter : IValueConverter
{
    // The desktop poster tile is 174 DIPs wide (348 device pixels at 200% scaling).
    // Decoding originals at full resolution made every wall rebuild expensive.
    private const int PosterDecodePixelWidth = 400;

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string path ||
            Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ||
            !File.Exists(path)) return null;

        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = PosterDecodePixelWidth;
            image.StreamSource = input;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
