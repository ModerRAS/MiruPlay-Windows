using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class BundledLibMpvRuntimeTests
{
    [Fact]
    public void BundledRuntimeLoadsPrivateDependenciesAndExposesAes67Output()
    {
        var runtimeDirectory = Path.Combine(AppContext.BaseDirectory, "runtime", "libmpv");
        var libraryPath = Path.Combine(runtimeDirectory, "libmpv-2.dll");
        if (!File.Exists(libraryPath)) return; // Source-only unit runs do not acquire the optional runtime.
        Assert.True(File.Exists(Path.Combine(runtimeDirectory, "aes67_tx_ffi.dll")));

        using var client = LibMpvClient.Create(libraryPath);
        Assert.Equal(0, client.SetOptionString("config", "no"));
        Assert.Equal(0, client.SetOptionString("vo", "null"));
        Assert.Equal(0, client.SetOptionString("vid", "no"));
        // The merged runtime keeps ad_orender and ao_asio alongside MiruPlay's ao_aes67.
        Assert.Equal(0, client.SetOptionString("ad-orender-library", Path.Combine(runtimeDirectory, "orender.dll")));
        Assert.Equal(0, client.Initialize());

        Assert.Contains("v0.42.0", client.GetPropertyString("mpv-version"));
        var devices = client.GetPropertyNode("audio-device-list")?.ArrayValue;
        Assert.NotNull(devices);
        Assert.Contains(devices, device => device.MapValue?["name"]?.StringValue == "aes67");
    }
}
