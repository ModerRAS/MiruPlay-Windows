using MiruPlay.Windows.Converters;

namespace MiruPlay.Windows.Tests;

public sealed class PosterImageConverterTests
{
    [Fact]
    public void LocalPosterIsLoadedWithoutKeepingTheFileLocked()
    {
        var path = Path.Combine(Path.GetTempPath(), $"miruplay-poster-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        try
        {
            var image = new PosterImageConverter().Convert(path, typeof(object), null!, System.Globalization.CultureInfo.InvariantCulture);

            Assert.NotNull(image);
            File.Delete(path);
            Assert.False(File.Exists(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LargePosterIsDecodedAtDisplayWidth()
    {
        var path = Path.Combine(Path.GetTempPath(), $"miruplay-poster-{Guid.NewGuid():N}.bmp");
        const int width = 800;
        const int height = 1200;
        var stride = (width * 3 + 3) & ~3;
        var pixels = stride * height;
        var bytes = new byte[54 + pixels];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 2);
        BitConverter.GetBytes(54).CopyTo(bytes, 10);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(width).CopyTo(bytes, 18);
        BitConverter.GetBytes(height).CopyTo(bytes, 22);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)24).CopyTo(bytes, 28);
        BitConverter.GetBytes(pixels).CopyTo(bytes, 34);
        File.WriteAllBytes(path, bytes);
        try
        {
            var image = Assert.IsType<System.Windows.Media.Imaging.BitmapImage>(
                new PosterImageConverter().Convert(path, typeof(object), null!, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(400, image.PixelWidth);
            Assert.Equal(600, image.PixelHeight);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void RemotePosterIsNotFetchedByWpfBinding()
    {
        var image = new PosterImageConverter().Convert(
            "https://example.invalid/poster.png",
            typeof(object),
            null!,
            System.Globalization.CultureInfo.InvariantCulture);

        Assert.Null(image);
    }
}
