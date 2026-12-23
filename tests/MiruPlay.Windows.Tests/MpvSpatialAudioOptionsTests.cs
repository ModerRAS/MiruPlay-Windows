using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class MpvSpatialAudioOptionsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "miruplay-spatial-" + Guid.NewGuid().ToString("N"));

    public MpvSpatialAudioOptionsTests() => Directory.CreateDirectory(_directory);
    public void Dispose() { try { Directory.Delete(_directory, true); } catch (IOException) { } }

    [Fact]
    public void SpatialAudioIsOffByDefaultAndKeepsPassthroughDefault()
    {
        var store = new AppSettingsStore(Path.Combine(_directory, "settings.json"));
        var settings = store.Load();

        Assert.False(settings.AudioSpatialEnabled);
        Assert.Equal("7.1.4", settings.AudioSpatialLayout);
        Assert.Equal("wasapi", settings.AudioSpatialOutput);
        Assert.Empty(MpvSpatialAudioOptions.BuildArguments(settings, "C:\\runtime"));
    }

    [Fact]
    public void SpatialDecodeArgumentsPointAtTheRuntimeEngineAndAllThreeBridges()
    {
        var settings = new AppSettings(AudioSpatialEnabled: true, AudioSpatialLayout: "9.1.6");

        var arguments = MpvSpatialAudioOptions.BuildArguments(settings, "C:\\MiruPlay\\runtime\\libmpv", "C:\\MiruPlay\\configs");

        Assert.Contains("--ad=orender,lavc", arguments);
        Assert.Contains("--ad-orender-library=C:\\MiruPlay\\runtime\\libmpv\\orender.dll", arguments);
        Assert.Contains(arguments, item => item.StartsWith("--ad-orender-bridge-path=", StringComparison.Ordinal)
            && item.Contains("harletty_dolby_bridge.dll") && item.Contains("harletty_dts_bridge.dll")
            && item.Contains("harletty_iamf_bridge.dll") && item.Count(ch => ch == ';') == 2);
        Assert.Contains("--ad-orender-config=C:\\MiruPlay\\configs\\9.1.6.config.yaml", arguments);
        Assert.Contains("--ad-orender-channel-mode=host", arguments);
        Assert.Contains("--ad-orender-host-decoder=lavc", arguments);
        Assert.Contains("--ad-orender-osc=no", arguments);
        Assert.Contains("--audio-channels=auto", arguments);
        Assert.DoesNotContain("--ao=asio", arguments);
        Assert.Equal(16, MpvSpatialAudioOptions.ChannelCount("9.1.6"));
        Assert.Equal(12, MpvSpatialAudioOptions.ChannelCount("7.1.4"));
    }

    [Fact]
    public void AsioOutputSelectsTheAsioAudioDeviceAndYieldsToAes67()
    {
        var asio = new AppSettings(
            AudioSpatialEnabled: true,
            AudioSpatialOutput: "asio",
            AudioSpatialAsioDevice: "ASIO4ALL v2");

        var arguments = MpvSpatialAudioOptions.BuildArguments(asio, "C:\\runtime");

        Assert.True(MpvSpatialAudioOptions.UsesAsio(asio));
        Assert.Contains("--ao=asio", arguments);
        Assert.Contains("--asio-device=ASIO4ALL v2", arguments);
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("--ao-asio-device=", StringComparison.Ordinal));

        var aes67 = asio with { AudioAes67Enabled = true, AudioAes67Interface = "192.168.1.20" };
        Assert.False(MpvSpatialAudioOptions.UsesAsio(aes67));
        Assert.DoesNotContain("--ao=asio", MpvSpatialAudioOptions.BuildArguments(aes67, "C:\\runtime"));
    }

    [Fact]
    public void SpatialLayoutListCoversAllLegacyAndDolbyOverheadConfigurations()
    {
        var expected = new Dictionary<string, int>
        {
            ["2.0"] = 2, ["2.1"] = 3, ["2.1.2"] = 5, ["3.1.2"] = 6,
            ["4.0"] = 4, ["4.1"] = 5, ["4.1.2"] = 7, ["4.1.4"] = 9,
            ["5.0"] = 5, ["5.1"] = 6, ["5.1.2"] = 8, ["5.1.4"] = 10,
            ["6.1"] = 7, ["7.1"] = 8, ["7.1.2"] = 10, ["7.1.4"] = 12,
            ["7.1.6"] = 14, ["9.1.2"] = 12, ["9.1.4"] = 14, ["9.1.6"] = 16,
        };

        Assert.Equal(expected.Keys, MpvSpatialAudioOptions.SupportedLayouts);
        foreach (var pair in expected)
        {
            Assert.Equal(pair.Key, MpvSpatialAudioOptions.NormalizeLayout(pair.Key));
            Assert.Equal(pair.Value, MpvSpatialAudioOptions.ChannelCount(pair.Key));
        }
    }

    [Fact]
    public void SpatialSettingsRoundTripAndNormalizeUnknownValues()
    {
        var path = Path.Combine(_directory, "settings.json");
        var store = new AppSettingsStore(path);
        store.Save(new AppSettings(
            AudioSpatialEnabled: true,
            AudioSpatialLayout: "9.1.6",
            AudioSpatialOutput: "asio",
            AudioSpatialAsioDevice: "  ASIO4ALL v2  ",
            AudioPassthroughMode: "force"));

        var loaded = store.Load();

        Assert.True(loaded.AudioSpatialEnabled);
        Assert.Equal("9.1.6", loaded.AudioSpatialLayout);
        Assert.Equal("asio", loaded.AudioSpatialOutput);
        Assert.Equal("ASIO4ALL v2", loaded.AudioSpatialAsioDevice);
        Assert.Equal("off", loaded.AudioPassthroughMode);
        Assert.Equal("7.1.4", MpvSpatialAudioOptions.NormalizeLayout("bogus"));
        Assert.Equal("wasapi", MpvSpatialAudioOptions.NormalizeOutput("bogus"));
    }

    [Fact]
    public void EverySupportedLayoutShipsAnEmbeddedEngineConfig()
    {
        foreach (var layout in MpvSpatialAudioOptions.SupportedLayouts)
        {
            var config = Path.Combine(AppContext.BaseDirectory, "runtime", "spatial", "configs", layout + ".config.yaml");
            Assert.True(File.Exists(config), $"missing {config}");
            var text = File.ReadAllText(config);
            Assert.Contains("render:", text);
            Assert.Contains("output_channel_mapping: by_name", text);
            Assert.Contains("current_layout:", text);
            Assert.Contains("speakers:", text);
            Assert.Equal(MpvSpatialAudioOptions.ChannelCount(layout), text.Split("- name:").Length - 1);
        }
    }
}
