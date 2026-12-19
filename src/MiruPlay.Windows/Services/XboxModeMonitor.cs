namespace MiruPlay.Windows.Services;

/// <summary>
/// Watches the Windows Xbox mode state without touching UI. Native callbacks arrive on a
/// system thread, so refreshes are posted back to the UI thread and emitted only when the
/// state actually changes. Registering before the initial query avoids missing a transition
/// that happens during startup.
/// </summary>
internal sealed class XboxModeMonitor : IDisposable
{
    private readonly IXboxModeNative _native;
    private readonly Action<Action> _postToUi;
    private volatile bool _disposed;
    private bool _hasState;
    private bool _active;
    private bool _subscribed;

    /// <summary>Raised on the UI thread after the initial state, only when the state flips.</summary>
    public event Action<bool>? ActiveChanged;

    public XboxModeMonitor(IXboxModeNative native, Action<Action> postToUi)
    {
        _native = native;
        _postToUi = postToUi;
    }

    public bool IsMonitoring => _subscribed;

    public bool IsActive => _active;

    /// <summary>
    /// Subscribes for change notifications, then queries the current state.
    /// Returns the initial active state; false when the API is unavailable or inactive.
    /// </summary>
    public bool Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _subscribed = _native.TrySubscribe(OnNativeChanged);
        if (!_native.TryGetActive(out var active))
        {
            _hasState = false;
            _active = false;
            return false;
        }
        _hasState = true;
        _active = active;
        return active;
    }

    private void OnNativeChanged()
    {
        if (_disposed) return;
        try
        {
            _postToUi(Refresh);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or TaskCanceledException)
        {
            // The dispatcher is shutting down; state changes no longer matter.
        }
    }

    private void Refresh()
    {
        if (_disposed) return;
        if (!_native.TryGetActive(out var active)) return;
        if (!_hasState)
        {
            _hasState = true;
            _active = active;
            return;
        }
        if (active == _active) return;
        _active = active;
        ActiveChanged?.Invoke(active);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_subscribed)
        {
            _subscribed = false;
            _native.Unsubscribe();
        }
    }
}
