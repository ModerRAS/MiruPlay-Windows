using System.Diagnostics;
using System.Windows.Threading;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

public sealed class TvSchedulePosterLoaderTests
{
    private const string OnePixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    [Fact]
    public void LoadStartsWithoutBlockingAndBoundsConcurrentDownloads()
    {
        RunOnSta(() =>
        {
            var active = 0;
            var maxActive = 0;
            var downloads = 0;
            var loader = new TvSchedulePosterLoader(async (_, cancellationToken) =>
            {
                Interlocked.Increment(ref downloads);
                var now = Interlocked.Increment(ref active);
                if (now > Volatile.Read(ref maxActive))
                {
                    while (true)
                    {
                        var seen = Volatile.Read(ref maxActive);
                        if (now <= seen || Interlocked.CompareExchange(ref maxActive, now, seen) == seen) break;
                    }
                }
                try
                {
                    await Task.Delay(30, cancellationToken).ConfigureAwait(false);
                    return Convert.FromBase64String(OnePixelPng);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            });
            try
            {
                loader.BeginGeneration();
                var cards = new List<TvPosterCard>();
                var requests = new List<(TvPosterCard Card, string? Url)>();
                for (var index = 0; index < 48; index++)
                {
                    var card = new TvPosterCard();
                    cards.Add(card);
                    requests.Add((card, $"https://poster.example/{index % 16}.png"));
                }

                var stopwatch = Stopwatch.StartNew();
                loader.Load(requests, Dispatcher.CurrentDispatcher);
                stopwatch.Stop();

                Assert.True(stopwatch.ElapsedMilliseconds < 500, $"Load blocked for {stopwatch.ElapsedMilliseconds}ms");
                PumpUntil(() => cards.All(card => card.PosterSource is not null));
                Assert.Equal(16, Volatile.Read(ref downloads));
                Assert.InRange(Volatile.Read(ref maxActive), 1, 4);
            }
            finally
            {
                loader.Dispose();
            }
        });
    }

    [Fact]
    public void PreviousGenerationIsCancelledAndCachedPostersAreReused()
    {
        RunOnSta(() =>
        {
            var firstDownload = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var downloads = 0;
            var loader = new TvSchedulePosterLoader((url, _) =>
            {
                Interlocked.Increment(ref downloads);
                return url.EndsWith("/old.png", StringComparison.Ordinal)
                    ? firstDownload.Task
                    : Task.FromResult<byte[]?>(Convert.FromBase64String(OnePixelPng));
            });
            try
            {
                loader.BeginGeneration();
                var oldCard = new TvPosterCard();
                loader.Load([(oldCard, "https://poster.example/old.png")], Dispatcher.CurrentDispatcher);

                loader.BeginGeneration();
                var freshCard = new TvPosterCard();
                loader.Load([(freshCard, "https://poster.example/fresh.png")], Dispatcher.CurrentDispatcher);
                PumpUntil(() => freshCard.PosterSource is not null);

                firstDownload.SetResult(Convert.FromBase64String(OnePixelPng));
                Thread.Sleep(80);
                PumpDispatcher();
                Assert.Null(oldCard.PosterSource);

                loader.BeginGeneration();
                var cachedCard = new TvPosterCard();
                var downloadsBeforeCacheHit = Volatile.Read(ref downloads);
                loader.Load([(cachedCard, "https://poster.example/fresh.png")], Dispatcher.CurrentDispatcher);
                Assert.Same(freshCard.PosterSource, cachedCard.PosterSource);
                Assert.Equal(downloadsBeforeCacheHit, Volatile.Read(ref downloads));
            }
            finally
            {
                loader.Dispose();
            }
        });
    }

    private static void RunOnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { WpfTestHost.EnsureStarted(); body(); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Poster loader test timed out");
        Assert.Null(failure);
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition() && stopwatch.ElapsedMilliseconds < 15_000)
        {
            PumpDispatcher();
            Thread.Sleep(5);
        }
        Assert.True(condition(), "Poster loading did not finish in time");
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
