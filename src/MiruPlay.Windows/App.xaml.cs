using System.Configuration;
using System.Data;
using System.Windows;
using MiruPlay.Windows.Services;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application, IDisposable
{
    private Mutex? _instanceMutex;
    private MainWindow? _desktopWindow;
    private TvShellWindow? _tvWindow;
    private AutoUpdateScheduler? _autoUpdateScheduler;
    private XboxModeMonitor? _xboxModeMonitor;
    private bool _tvDemo;
    private bool _tvEnteredByXboxMode;
    private bool _shuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) => LogCrash("dispatcher", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogCrash("domain", args.ExceptionObject as Exception);
        if (NeteaseBridgeElevatedApply.TryParse(e.Args, out var bridgeApplyRequest) && bridgeApplyRequest is not null)
        {
            // UAC-elevated helper for installing BetterNCM and the bridge plugin into the NetEase folder.
            Shutdown(NeteaseBridgeElevatedApply.Run(bridgeApplyRequest));
            return;
        }
        _instanceMutex = new Mutex(true, $"Local\\MiruPlay.Windows.{System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value}", out var isFirstInstance);
        if (!isFirstInstance)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var background = e.Args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        var tvLaunch = TvLaunchArguments.Parse(e.Args);
        _tvDemo = tvLaunch.DemoBadge;
        var forceTv = tvLaunch.StartTv;
        AppLocale.Apply(new AppSettingsStore().Load().AppLanguage);
        _desktopWindow = new MainWindow(background);
        MainWindow = _desktopWindow;
        if (!forceTv)
        {
            var settings = new AppSettingsStore().Load();
            if (settings.TvModeEnabled) forceTv = true;
        }
        _autoUpdateScheduler = new AutoUpdateScheduler(
            () => new AppSettingsStore().Load(),
            _desktopWindow.AppUpdater,
            HandleAutoUpdateState);
        _desktopWindow.AttachAutoUpdateScheduler(_autoUpdateScheduler);
        _autoUpdateScheduler.Start();
        _xboxModeMonitor = new XboxModeMonitor(
            new XboxFullScreenExperienceNative(),
            action => Dispatcher.BeginInvoke(action));
        _xboxModeMonitor.ActiveChanged += OnXboxModeChanged;
        var enteredByXboxMode = false;
        if (!forceTv && _xboxModeMonitor.Start())
        {
            forceTv = true;
            enteredByXboxMode = true;
        }
        if (forceTv) EnterTvMode(tvLaunch.DemoBadge, tvLaunch.GamepadDemo, enteredByXboxMode);
        else _desktopWindow.Show();
    }

    /// <summary>Hides the desktop shell and opens the borderless TV shell in this process.</summary>
    internal void EnterTvMode(bool demo = false, bool gamepadDemo = false) =>
        EnterTvMode(demo, gamepadDemo, enteredByXboxMode: false);

    private void EnterTvMode(bool demo, bool gamepadDemo, bool enteredByXboxMode)
    {
        if (_tvWindow is not null || _shuttingDown) return;
        _desktopWindow?.Hide();
        var shell = new TvShellWindow(new TvShellOptions
        {
            DemoMode = demo || _tvDemo,
            GamepadDemo = gamepadDemo,
            EnableMusicBridge = true,
            AutoUpdate = _autoUpdateScheduler,
            ExitRequested = ReturnToDesktop,
        });
        _tvEnteredByXboxMode = enteredByXboxMode;
        _tvWindow = shell;
        shell.Closed += (_, _) =>
        {
            if (ReferenceEquals(_tvWindow, shell)) _tvWindow = null;
        };
        shell.Show();
        shell.Activate();
    }

    private void ReturnToDesktop()
    {
        _tvEnteredByXboxMode = false;
        _tvWindow = null;
        if (_shuttingDown || _desktopWindow is null) return;
        _desktopWindow.Show();
        _desktopWindow.WindowState = WindowState.Normal;
        _desktopWindow.Activate();
    }

    private void OnXboxModeChanged(bool active)
    {
        if (_shuttingDown) return;
        if (active)
        {
            // Only fill the gap from regular desktop mode; an explicit TV launch or
            // a manually opened TV session keeps its own exit behavior.
            if (_tvWindow is null) EnterTvMode(demo: false, gamepadDemo: false, enteredByXboxMode: true);
            return;
        }
        if (!_tvEnteredByXboxMode || _tvWindow is null) return;
        _tvWindow.ExitTvMode();
    }

    private void HandleAutoUpdateState(AutoUpdateState state)
    {
        _desktopWindow?.UpdateAutoUpdateUi(state);
        if ((state.Kind is AutoUpdateStateKind.Available or AutoUpdateStateKind.Ready) && state.VersionName is { Length: > 0 } version)
            _tvWindow?.NotifyUpdateAvailable(version);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _shuttingDown = true;
        _xboxModeMonitor?.Dispose();
        _xboxModeMonitor = null;
        _autoUpdateScheduler?.Dispose();
        _autoUpdateScheduler = null;
        Dispose();
        base.OnExit(e);
    }

    private static void LogCrash(string source, Exception? error)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "miruplay-crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:O}] {source}: {error}\n\n");
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
        {
            // Crash logging must never mask the original failure.
        }
    }

    public void Dispose()
    {
        ReleaseInstanceMutex();
        GC.SuppressFinalize(this);
    }

    internal void ReleaseInstanceMutex()
    {
        if (_instanceMutex is null) return;
        try
        {
            _instanceMutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Mutex was not owned by this thread during shutdown; nothing to release.
        }
        _instanceMutex.Dispose();
        _instanceMutex = null;
    }
}
