using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiruPlay.Windows.Services;

/// <summary>Bounded, credential-free artwork loader for public NetEase CDN images.</summary>
public sealed class NeteaseArtworkCache : IDisposable
{
    private const int MaxImageBytes = 5 * 1024 * 1024;
    private const int MaxCachedImages = 160;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _downloadGate = new(3, 3);
    private readonly ConcurrentDictionary<string, Task<ImageSource?>> _images = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();

    public NeteaseArtworkCache() : this(new HttpClientHandler()) { }

    internal NeteaseArtworkCache(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", AppVersion.UserAgent);
    }

    public static bool IsAllowedArtworkUri(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && (uri.Host.Equals("music.126.net", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase));
    }

    public Task<ImageSource?> LoadAsync(string? url)
    {
        if (_lifetime.IsCancellationRequested || !IsAllowedArtworkUri(url)) return Task.FromResult<ImageSource?>(null);
        var image = _images.GetOrAdd(url!, LoadCoreAsync);
        while (_images.Count > MaxCachedImages) { var oldest = _images.Keys.FirstOrDefault(); if (oldest is null || oldest == url || !_images.TryRemove(oldest, out _)) break; }
        return image;
    }

    private async Task<ImageSource?> LoadCoreAsync(string url)
    {
        try
        {
            await _downloadGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _lifetime.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength is > MaxImageBytes) return null;
            if (response.Content.Headers.ContentType?.MediaType is not ("image/jpeg" or "image/jpg" or "image/png" or "image/webp")) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(_lifetime.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(chunk, _lifetime.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxImageBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile; bitmap.DecodePixelWidth = 480; bitmap.StreamSource = buffer; bitmap.EndInit(); bitmap.Freeze();
            return bitmap;
            }
            finally { _downloadGate.Release(); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException or NotSupportedException or InvalidOperationException) { return null; }
    }

    public void Dispose()
    {
        _lifetime.Cancel(); _http.Dispose(); _images.Clear(); _lifetime.Dispose();
    }
}
