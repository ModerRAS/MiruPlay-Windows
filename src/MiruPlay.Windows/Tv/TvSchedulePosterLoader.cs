using System.Collections.Concurrent;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiruPlay.Windows.Tv;

/// <summary>
/// Loads remote schedule posters with bounded network/decode concurrency, caches
/// the frozen thumbnails, and applies them to cards in coalesced UI batches.
/// Schedule weeks can contain 100+ remote images; downloading and decoding all
/// of them on the UI thread froze the large-screen page on entry and week switch.
/// </summary>
internal sealed class TvSchedulePosterLoader : IDisposable
{
    private const int DecodePixelWidth = 220;
    private const int MaxConcurrentDownloads = 4;
    private const int CacheCapacity = 160;

    private readonly Func<string, CancellationToken, Task<byte[]?>> _download;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, BitmapImage> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _cacheOrder = new();
    private readonly SemaphoreSlim _downloadGate = new(MaxConcurrentDownloads, MaxConcurrentDownloads);
    private readonly ConcurrentQueue<(long Version, TvPosterCard Card, BitmapImage Image)> _pendingApplies = new();
    private CancellationTokenSource? _generationCancellation;
    private long _generation;
    private Dispatcher? _dispatcher;
    private int _applyScheduled;
    private volatile bool _disposed;

    public TvSchedulePosterLoader(Func<string, CancellationToken, Task<byte[]?>> download)
    {
        _download = download ?? throw new ArgumentNullException(nameof(download));
    }

    /// <summary>Starts a new schedule week; in-flight work for the previous week is ignored.</summary>
    public void BeginGeneration()
    {
        if (_disposed) return;
        var previous = Interlocked.Exchange(ref _generationCancellation, new CancellationTokenSource());
        previous?.Cancel();
        Interlocked.Increment(ref _generation);
    }

    public void Load(IReadOnlyList<(TvPosterCard Card, string? Url)> requests, Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (_disposed) return;
        _dispatcher = dispatcher;
        var version = Volatile.Read(ref _generation);
        var cancellationToken = _generationCancellation?.Token ?? CancellationToken.None;
        if (cancellationToken.IsCancellationRequested) return;
        var pendingByUrl = new Dictionary<string, List<TvPosterCard>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (card, rawUrl) in requests)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) continue;
            var url = rawUrl.Trim();
            if (TryGetCached(url, out var cached))
            {
                card.PosterSource = cached;
                continue;
            }
            if (!pendingByUrl.TryGetValue(url, out var cards))
            {
                cards = [];
                pendingByUrl[url] = cards;
            }
            cards.Add(card);
        }
        foreach (var (url, cards) in pendingByUrl)
            _ = Task.Run(() => LoadGroupAsync(version, url, cards, cancellationToken));
    }

    private async Task LoadGroupAsync(long version, string url, List<TvPosterCard> cards, CancellationToken cancellationToken)
    {
        BitmapImage? image = null;
        if (cancellationToken.IsCancellationRequested) return;
        try
        {
            await _downloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var bytes = await _download(url, cancellationToken).ConfigureAwait(false);
                if (bytes is not null && !cancellationToken.IsCancellationRequested)
                    image = Decode(bytes);
            }
            finally
            {
                _downloadGate.Release();
            }
        }
        catch (Exception error) when (error is IOException or HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            // A failed or cancelled poster must never hide the schedule entry.
        }
        if (image is null || _disposed || cancellationToken.IsCancellationRequested || version != Volatile.Read(ref _generation)) return;
        Remember(url, image);
        foreach (var card in cards) _pendingApplies.Enqueue((version, card, image));
        if (Interlocked.Exchange(ref _applyScheduled, 1) == 0) ScheduleApply();
    }

    private static BitmapImage? Decode(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = DecodePixelWidth;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private bool TryGetCached(string url, out BitmapImage image)
    {
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(url, out image!)) return true;
        }
        image = null!;
        return false;
    }

    private void Remember(string url, BitmapImage image)
    {
        lock (_cacheGate)
        {
            if (_cache.ContainsKey(url)) return;
            _cache[url] = image;
            _cacheOrder.Enqueue(url);
            while (_cache.Count > CacheCapacity && _cacheOrder.TryDequeue(out var oldest))
                _cache.Remove(oldest);
        }
    }

    private void ScheduleApply()
    {
        var dispatcher = _dispatcher;
        if (_disposed || dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            Interlocked.Exchange(ref _applyScheduled, 0);
            return;
        }
        try
        {
            // Apply all completed images in one dispatcher turn so the schedule
            // layout runs once instead of being re-measured for each poster.
            _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainApplies));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _applyScheduled, 0);
        }
    }

    private void DrainApplies()
    {
        try
        {
            var current = Volatile.Read(ref _generation);
            while (_pendingApplies.TryDequeue(out var pending))
            {
                if (!_disposed && pending.Version == current) pending.Card.PosterSource = pending.Image;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _applyScheduled, 0);
            if (!_disposed && !_pendingApplies.IsEmpty && Interlocked.Exchange(ref _applyScheduled, 1) == 0) ScheduleApply();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var cancellation = Interlocked.Exchange(ref _generationCancellation, null);
        cancellation?.Cancel();
        while (_pendingApplies.TryDequeue(out _)) { }
    }
}
