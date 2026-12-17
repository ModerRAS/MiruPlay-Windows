using System.Windows;
using MiruPlay.Windows.Converters;

namespace MiruPlay.Windows.Tests;

/// <summary>
/// WPF allows a single Application per AppDomain. UI tests run on separate STA
/// threads, so they share this application for the lifetime of the test process
/// and never shut it down between tests.
/// </summary>
internal static class WpfTestHost
{
    private static readonly object Gate = new();
    private static Application? _application;

    public static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_application is not null) return;
            _application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var resources = _application.Resources;
            resources["PosterImageConverter"] = new PosterImageConverter();
            resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
            resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
                new Uri("/MiruPlay;component/Themes/MiruPlayTheme.xaml", UriKind.Relative)));
        }
    }
}