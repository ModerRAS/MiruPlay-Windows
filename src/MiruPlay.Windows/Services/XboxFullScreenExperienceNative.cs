using System.Runtime.InteropServices;

namespace MiruPlay.Windows.Services;

/// <summary>Thin boundary around the Windows Xbox mode (gaming full screen experience) APIs.</summary>
internal interface IXboxModeNative
{
    /// <summary>Queries the current state; false when the API set is unavailable or the query fails.</summary>
    bool TryGetActive(out bool active);

    /// <summary>Registers the change callback; false when unsupported or registration failed.</summary>
    bool TrySubscribe(Action changed);

    void Unsubscribe();
}

/// <summary>
/// Read-only Win32 bridge for Xbox mode / gaming full screen experience
/// (gamingexperience.h, api-ms-win-gaming-experience-l1-1-0). Querying and subscribing
/// need neither an MSIX package extension nor LAF approval; changing the state would.
/// </summary>
internal sealed class XboxFullScreenExperienceNative : IXboxModeNative
{
    private const string GamingExperienceApiSet = "api-ms-win-gaming-experience-l1-1-0";
    private const int S_OK = 0;

    private readonly object _gate = new();
    private readonly GamingFullScreenExperienceChangeRoutine _callback;
    private Action? _changed;
    private IntPtr _registration;
    private bool _apiSetAvailable = CheckApiSet();

    internal XboxFullScreenExperienceNative()
    {
        // Native code holds this function pointer until Unregister returns, so keep it rooted.
        _callback = OnNativeChanged;
    }

    public bool TryGetActive(out bool active)
    {
        active = false;
        // Official contract: check IsApiSetImplemented first and never call the exports otherwise.
        if (!Volatile.Read(ref _apiSetAvailable)) return false;
        try
        {
            active = IsGamingFullScreenExperienceActive();
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Volatile.Write(ref _apiSetAvailable, false);
            active = false;
            return false;
        }
    }

    public bool TrySubscribe(Action changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        if (!Volatile.Read(ref _apiSetAvailable)) return false;
        lock (_gate)
        {
            if (!Volatile.Read(ref _apiSetAvailable)) return false;
            if (_registration != IntPtr.Zero) return true;
            if (_changed is not null) return false;

            // The callback may run before Register returns, so publish it first.
            Volatile.Write(ref _changed, changed);
            var context = GCHandle.Alloc(this);
            try
            {
                var hr = RegisterGamingFullScreenExperienceChangeNotification(
                    _callback, GCHandle.ToIntPtr(context), out var registration);
                if (hr != S_OK || registration == IntPtr.Zero)
                {
                    // Failure or an unsupported feature (S_OK + NULL handle) registers no callback.
                    Volatile.Write(ref _changed, null);
                    context.Free();
                    return false;
                }
                _registration = registration;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                Volatile.Write(ref _changed, null);
                context.Free();
                Volatile.Write(ref _apiSetAvailable, false);
                return false;
            }
        }
    }

    public void Unsubscribe()
    {
        lock (_gate)
        {
            if (_registration == IntPtr.Zero) return;
            var registration = _registration;
            _registration = IntPtr.Zero;
            Volatile.Write(ref _changed, null);
            try
            {
                UnregisterGamingFullScreenExperienceChangeNotification(registration);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                // The API set disappeared; there is no callback left to unsubscribe from.
            }
            // Deliberately do not free the GCHandle from the successful registration.
            // The docs state a callback may already be in flight after unregister returns;
            // this process-lifetime root keeps that context readable. There is one monitor per process.
        }
    }

    private void OnNativeChanged(IntPtr context)
    {
        try
        {
            if (context == IntPtr.Zero) return;
            if (GCHandle.FromIntPtr(context).Target is not XboxFullScreenExperienceNative owner) return;
            Volatile.Read(ref owner._changed)?.Invoke();
        }
        catch
        {
            // Never let a managed exception unwind through a native callback.
        }
    }

    private static bool CheckApiSet()
    {
        try
        {
            return IsApiSetImplemented(GamingExperienceApiSet);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void GamingFullScreenExperienceChangeRoutine(IntPtr context);

    [DllImport("api-ms-win-core-apiquery-l2-1-0.dll", ExactSpelling = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsApiSetImplemented([MarshalAs(UnmanagedType.LPStr)] string contract);

    [DllImport(GamingExperienceApiSet + ".dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsGamingFullScreenExperienceActive();

    [DllImport(GamingExperienceApiSet + ".dll", ExactSpelling = true)]
    private static extern int RegisterGamingFullScreenExperienceChangeNotification(
        GamingFullScreenExperienceChangeRoutine routine,
        IntPtr context,
        out IntPtr registration);

    [DllImport(GamingExperienceApiSet + ".dll", ExactSpelling = true)]
    private static extern void UnregisterGamingFullScreenExperienceChangeNotification(IntPtr registration);
}
