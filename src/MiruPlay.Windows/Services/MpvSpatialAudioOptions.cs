using System.Globalization;
using System.IO;

namespace MiruPlay.Windows.Services;

/// <summary>
/// Maps MiruPlay's spatial-audio settings to the ad_orender decoder from the
/// mpv-omniphony fork. Spatial decoding is opt-in: without AudioSpatialEnabled
/// no decoder options are emitted and playback stays on the normal FFmpeg path.
/// The rendered output is ordinary N-channel float PCM, so the existing AO
/// (WASAPI, ASIO or MiruPlay's AES67 bridge) carries it to the output device.
/// </summary>
public static class MpvSpatialAudioOptions
{
    public const string DefaultLayout = "7.1.4";
    public const string DefaultOutput = "wasapi";
    public static readonly IReadOnlyList<string> SupportedLayouts =
    [
        // Legacy layouts and the Dolby Atmos overhead speaker guide layouts.
        // The same renderer presets are usable with DTS:X; 7.1.6 covers DTS:X Pro.
        "2.0", "2.1", "2.1.2", "3.1.2", "4.0", "4.1", "4.1.2", "4.1.4",
        "5.0", "5.1", "5.1.2", "5.1.4", "6.1", "7.1", "7.1.2", "7.1.4",
        "7.1.6", "9.1.2", "9.1.4", "9.1.6",
    ];

    private static readonly string[] BridgeDllNames =
    [
        "harletty_dolby_bridge.dll",
        "harletty_dts_bridge.dll",
        "harletty_iamf_bridge.dll",
    ];

    public static string NormalizeLayout(string? value)
    {
        var trimmed = value?.Trim();
        return SupportedLayouts.FirstOrDefault(item => item.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
               ?? DefaultLayout;
    }

    public static string NormalizeOutput(string? value) =>
        string.Equals(value?.Trim(), "asio", StringComparison.OrdinalIgnoreCase) ? "asio" : DefaultOutput;

    public static string NormalizeAsioDevice(string? value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        return trimmed.Length <= 128 ? trimmed : trimmed[..128];
    }

    public static int ChannelCount(string layout) => NormalizeLayout(layout) switch
    {
        "2.0" => 2,
        "2.1" => 3,
        "2.1.2" => 5,
        "3.1.2" => 6,
        "4.0" => 4,
        "4.1" => 5,
        "4.1.2" => 7,
        "4.1.4" => 9,
        "5.0" => 5,
        "5.1" => 6,
        "5.1.2" => 8,
        "5.1.4" => 10,
        "6.1" => 7,
        "7.1" => 8,
        "7.1.2" => 10,
        "7.1.4" => 12,
        "7.1.6" => 14,
        "9.1.2" => 12,
        "9.1.4" => 14,
        "9.1.6" => 16,
        _ => 0,
    };

    /// <summary>Runtime folder holding libmpv-2.dll, orender.dll and the bridge DLLs.</summary>
    public static string ResolveRuntimeDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "runtime", "libmpv");

    public static string ResolveConfigDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "runtime", "spatial", "configs");

    /// <summary>True when the selected output is ASIO rather than the default WASAPI path.</summary>
    public static bool UsesAsio(AppSettings settings) =>
        settings.AudioSpatialEnabled && !settings.AudioAes67Enabled
        && NormalizeOutput(settings.AudioSpatialOutput) == "asio";

    public static IReadOnlyList<string> BuildArguments(
        AppSettings settings,
        string runtimeDirectory,
        string? configDirectory = null)
    {
        if (!settings.AudioSpatialEnabled) return [];
        var layout = NormalizeLayout(settings.AudioSpatialLayout);
        var config = Path.Combine(configDirectory ?? ResolveConfigDirectory(), layout + ".config.yaml");
        var bridges = string.Join(";", BridgeDllNames.Select(name => Path.Combine(runtimeDirectory, name)));
        var arguments = new List<string>
        {
            "--ad=orender,lavc",
            "--ad-orender-library=" + Path.Combine(runtimeDirectory, "orender.dll"),
            "--ad-orender-bridge-path=" + bridges,
            "--ad-orender-config=" + config,
            // Object tracks are VBAP-rendered; plain channel tracks keep the
            // native FFmpeg decoder so ordinary 2.0/5.1 playback is unchanged.
            "--ad-orender-channel-mode=host",
            "--ad-orender-host-decoder=lavc",
            "--ad-orender-osc=no",
            // Never let auto-safe silently fold the rendered layout down to stereo.
            "--audio-channels=auto",
        };
        if (UsesAsio(settings))
        {
            arguments.Add("--ao=asio");
            var device = NormalizeAsioDevice(settings.AudioSpatialAsioDevice);
            if (device.Length > 0) arguments.Add("--asio-device=" + device);
        }
        return arguments;
    }
}
