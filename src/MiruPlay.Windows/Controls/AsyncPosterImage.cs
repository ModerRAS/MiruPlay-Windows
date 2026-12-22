using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiruPlay.Windows.Controls;

/// <summary>
/// Loads local poster tiles off the UI thread. The previous value converter decoded
/// every poster synchronously while WPF measured the wall, so rebuilding or paging
/// the library froze the window for seconds and kept repeating the decode work.
/// </summary>
public static class AsyncPosterImage
{
    private const int DecodePixelWidth = 400;
    private const int CacheCapacity = 160;
    private static readonly ConcurrentDictionary<string, BitmapImage> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Lazy<Task<BitmapImage?>>> Pending = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim DecodeGate = new(4, 4);
    private static readonly ConcurrentQueue<(Image Target, string Path, BitmapImage Bitmap)> PendingApplies = new();
    private static readonly object CacheGate = new();
    private static Dispatcher? _applyDispatcher;
    private static int _applyScheduled;
    private static readonly Queue<string> CacheOrder = new();

    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source",
        typeof(string),
        typeof(AsyncPosterImage),
        new PropertyMetadata(null, OnSourceChanged));

    public static string? GetSource(DependencyObject element) => (string?)element.GetValue(SourceProperty);

    public static void SetSource(DependencyObject element, string? value) => element.SetValue(SourceProperty, value);

    private static void OnSourceChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is not Image image) return;
        var path = args.NewValue as string;
        if (string.IsNullOrWhiteSpace(path) ||
            Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            image.Source = null;
            return;
        }
        if (Cache.TryGetValue(path, out var cached))
        {
            image.Source = cached;
            return;
        }
        image.Source = null;
        _ = LoadAndApplyAsync(image, path);
    }

    private static async Task LoadAndApplyAsync(Image image, string path)
    {
        var bitmap = await LoadAsync(path).ConfigureAwait(false);
        if (bitmap is null || image.Dispatcher.HasShutdownStarted || image.Dispatcher.HasShutdownFinished) return;
        QueueApply(image, path, bitmap);
    }

    private static void QueueApply(Image image, string path, BitmapImage bitmap)
    {
        PendingApplies.Enqueue((image, path, bitmap));
        _applyDispatcher = image.Dispatcher;
        if (Interlocked.Exchange(ref _applyScheduled, 1) == 0) ScheduleApply();
    }

    private static void ScheduleApply()
    {
        var dispatcher = _applyDispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            Interlocked.Exchange(ref _applyScheduled, 0);
            return;
        }
        try
        {
            // Assigning sources in one dispatcher turn causes a single wall layout pass.
            // One image per turn re-measured every card again and made the burst visible
            // as a long unresponsive frame even though decoding happened in the background.
            _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainApplies));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _applyScheduled, 0);
        }
    }

    private static void DrainApplies()
    {
        while (PendingApplies.TryDequeue(out var pending)) Apply(pending.Target, pending.Path, pending.Bitmap);
        Interlocked.Exchange(ref _applyScheduled, 0);
        if (!PendingApplies.IsEmpty && Interlocked.Exchange(ref _applyScheduled, 1) == 0) ScheduleApply();
    }

    private static void Apply(Image image, string path, BitmapImage bitmap)
    {
        // The wall is rebuilt on refresh; a recycled Image may already show another poster.
        if (string.Equals(GetSource(image), path, StringComparison.Ordinal)) image.Source = bitmap;
    }

    private static async Task<BitmapImage?> LoadAsync(string path)
    {
        var pending = Pending.GetOrAdd(path, static key => new Lazy<Task<BitmapImage?>>(() => Task.Run(() => DecodeThrottledAsync(key))));
        try
        {
            var bitmap = await pending.Value.ConfigureAwait(false);
            if (bitmap is not null) Remember(path, bitmap);
            return bitmap;
        }
        finally
        {
            Pending.TryRemove(new KeyValuePair<string, Lazy<Task<BitmapImage?>>>(path, pending));
        }
    }

    private static async Task<BitmapImage?> DecodeThrottledAsync(string path)
    {
        await DecodeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return Decode(path);
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    private static BitmapImage? Decode(string path)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = DecodePixelWidth;
            image.StreamSource = input;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static void Remember(string path, BitmapImage bitmap)
    {
        lock (CacheGate)
        {
            if (Cache.ContainsKey(path)) return;
            Cache[path] = bitmap;
            CacheOrder.Enqueue(path);
            while (Cache.Count > CacheCapacity && CacheOrder.TryDequeue(out var expired))
                Cache.TryRemove(expired, out _);
        }
    }
}
