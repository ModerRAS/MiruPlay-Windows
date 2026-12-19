using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class XboxModeMonitorTests
{
    private static readonly string[] SubscribeThenQuery = ["subscribe", "query"];
    private static readonly bool[] TrueOnly = [true];
    private static readonly bool[] TrueThenFalse = [true, false];

    [Fact]
    public void StartSubscribesBeforeQueryingAndReportsInitialState()
    {
        var native = new FakeNative { Active = true };
        using var monitor = new XboxModeMonitor(native, _ => { });

        Assert.True(monitor.Start());
        Assert.True(monitor.IsMonitoring);
        Assert.True(monitor.IsActive);
        Assert.Equal(SubscribeThenQuery, native.Calls);
    }

    [Fact]
    public void RuntimeTransitionsAreDispatchedAndRaisedOnlyOnChanges()
    {
        var native = new FakeNative();
        var posted = new Queue<Action>();
        using var monitor = new XboxModeMonitor(native, posted.Enqueue);
        var changes = new List<bool>();
        monitor.ActiveChanged += changes.Add;

        Assert.False(monitor.Start());
        Assert.Empty(changes);

        native.Active = true;
        native.RaiseChanged();
        Assert.Empty(changes);
        Assert.Single(posted);
        posted.Dequeue()();
        Assert.Equal(TrueOnly, changes);
        Assert.True(monitor.IsActive);

        // Another notification without a state change must not re-enter TV mode.
        native.RaiseChanged();
        posted.Dequeue()();
        Assert.Equal(TrueOnly, changes);

        native.Active = false;
        native.RaiseChanged();
        posted.Dequeue()();
        Assert.Equal(TrueThenFalse, changes);
        Assert.False(monitor.IsActive);
    }

    [Fact]
    public void DuplicateNotificationsCoalesceWhenUiThreadCatchesUp()
    {
        var native = new FakeNative();
        var posted = new Queue<Action>();
        using var monitor = new XboxModeMonitor(native, posted.Enqueue);
        var changes = new List<bool>();
        monitor.ActiveChanged += changes.Add;
        monitor.Start();

        native.Active = true;
        native.RaiseChanged();
        native.RaiseChanged();
        native.RaiseChanged();
        while (posted.Count > 0) posted.Dequeue()();

        Assert.Equal(TrueOnly, changes);
    }

    [Fact]
    public void FailedNotificationRegistrationStillDetectsStateAtStartup()
    {
        var native = new FakeNative { Active = true, SubscribeSucceeds = false };
        using var monitor = new XboxModeMonitor(native, _ => { });
        var changes = new List<bool>();
        monitor.ActiveChanged += changes.Add;

        Assert.True(monitor.Start());
        Assert.False(monitor.IsMonitoring);
        Assert.Empty(changes);
    }

    [Fact]
    public void UnavailableApiFallsBackToInactiveDesktop()
    {
        var native = new FakeNative { Active = true, QueryAvailable = false, SubscribeSucceeds = false };
        using var monitor = new XboxModeMonitor(native, _ => { });

        Assert.False(monitor.Start());
        Assert.False(monitor.IsActive);
    }

    [Fact]
    public void DisposeUnsubscribesOnceAndIgnoresQueuedRefreshes()
    {
        var native = new FakeNative();
        var posted = new Queue<Action>();
        var monitor = new XboxModeMonitor(native, posted.Enqueue);
        var changes = new List<bool>();
        monitor.ActiveChanged += changes.Add;
        monitor.Start();
        native.Active = true;
        native.RaiseChanged();

        monitor.Dispose();
        monitor.Dispose();
        while (posted.Count > 0) posted.Dequeue()();

        Assert.Equal(1, native.UnsubscribeCount);
        Assert.Empty(changes);
    }

    [Fact]
    public void InFlightNativeCallbackAfterDisposeDoesNotPostWork()
    {
        var native = new FakeNative();
        var posted = new Queue<Action>();
        var monitor = new XboxModeMonitor(native, posted.Enqueue);
        monitor.Start();
        var inFlight = native.Changed;
        Assert.NotNull(inFlight);

        monitor.Dispose();
        inFlight();

        Assert.Empty(posted);
    }

    [Fact]
    public void DispatcherShutdownDuringPostDoesNotEscapeNativeCallback()
    {
        var native = new FakeNative();
        using var monitor = new XboxModeMonitor(native, _ => throw new InvalidOperationException("dispatcher shut down"));
        monitor.Start();

        var error = Record.Exception(native.RaiseChanged);

        Assert.Null(error);
    }

    private sealed class FakeNative : IXboxModeNative
    {
        public readonly List<string> Calls = [];
        public bool Active;
        public bool QueryAvailable = true;
        public bool SubscribeSucceeds = true;
        public int UnsubscribeCount;
        public Action? Changed { get; private set; }

        public bool TryGetActive(out bool active)
        {
            Calls.Add("query");
            active = QueryAvailable && Active;
            return QueryAvailable;
        }

        public bool TrySubscribe(Action changed)
        {
            Calls.Add("subscribe");
            if (!SubscribeSucceeds) return false;
            Changed = changed;
            return true;
        }

        public void Unsubscribe()
        {
            Calls.Add("unsubscribe");
            UnsubscribeCount++;
            Changed = null;
        }

        public void RaiseChanged() => Changed?.Invoke();
    }
}
