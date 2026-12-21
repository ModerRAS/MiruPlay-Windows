using System.Net.NetworkInformation;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class MpvAes67OutputOptionsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"miruplay-aes67-settings-{Guid.NewGuid():N}");

    public MpvAes67OutputOptionsTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void DisabledAes67ContributesNoMpvArguments()
    {
        Assert.Empty(MpvAes67OutputOptions.BuildArguments(new AppSettings()));
    }

    [Fact]
    public void EnabledAes67PinsTheCustomAoAndExplicitNetworkConfiguration()
    {
        var settings = new AppSettings(
            AudioAes67Enabled: true,
            AudioAes67Interface: " 192.168.10.20 ",
            AudioAes67Destination: "239.69.12.34",
            AudioAes67Port: 5006,
            AudioAes67Sap: true);

        Assert.Equal([
            "--ao=aes67",
            "--ao-aes67-interface=192.168.10.20",
            "--ao-aes67-destination=239.69.12.34",
            "--ao-aes67-port=5006",
            "--ao-aes67-sap=yes",
            "--ao-aes67-ttl=32",
            "--ao-aes67-encoding=l24",
            "--ao-aes67-packet-time-us=1000",
            "--ao-aes67-sap-interval-ms=30000",
            "--ao-aes67-lock-timeout-ms=8000",
            "--ao-aes67-output-delay-ms=20",
            "--ao-aes67-ptp-domain=0",
            "--ao-aes67-payload-type=97",
        ], MpvAes67OutputOptions.BuildArguments(settings));
    }

    [Fact]
    public void AdvancedAes67TransportParametersReachTheCustomAo()
    {
        var settings = new AppSettings(
            AudioAes67Enabled: true,
            AudioAes67Interface: "192.168.10.20",
            AudioAes67PayloadType: 127,
            AudioAes67Ttl: 8,
            AudioAes67Encoding: " L16 ",
            AudioAes67PacketTimeUs: 4000,
            AudioAes67SapIntervalMs: 5000,
            AudioAes67LockTimeoutMs: 1234,
            AudioAes67OutputDelayMs: 35,
            AudioAes67PtpDomain: 7);

        var arguments = MpvAes67OutputOptions.BuildArguments(settings);

        Assert.Contains("--ao-aes67-payload-type=127", arguments);
        Assert.Contains("--ao-aes67-ttl=8", arguments);
        Assert.Contains("--ao-aes67-encoding=l16", arguments);
        Assert.Contains("--ao-aes67-packet-time-us=4000", arguments);
        Assert.Contains("--ao-aes67-sap-interval-ms=5000", arguments);
        Assert.Contains("--ao-aes67-lock-timeout-ms=1234", arguments);
        Assert.Contains("--ao-aes67-output-delay-ms=35", arguments);
        Assert.Contains("--ao-aes67-ptp-domain=7", arguments);
    }

    [Fact]
    public void TransportParametersNormalizeOutOfRangeValuesToVerifiedDefaults()
    {
        // MiruPlay AES67 advanced ranges mirror aes67-tx 0.1.0 Config::resolve.
        Assert.Equal(96, MpvAes67OutputOptions.NormalizePayloadType(96));
        Assert.Equal(127, MpvAes67OutputOptions.NormalizePayloadType(127));
        Assert.Equal(97, MpvAes67OutputOptions.NormalizePayloadType(95));
        Assert.Equal(97, MpvAes67OutputOptions.NormalizePayloadType(128));
        Assert.Equal(1, MpvAes67OutputOptions.NormalizeTtl(1));
        Assert.Equal(255, MpvAes67OutputOptions.NormalizeTtl(255));
        Assert.Equal(32, MpvAes67OutputOptions.NormalizeTtl(0));
        Assert.Equal(32, MpvAes67OutputOptions.NormalizeTtl(256));
        Assert.Equal("l24", MpvAes67OutputOptions.NormalizeEncoding("g711"));
        Assert.Equal("l16", MpvAes67OutputOptions.NormalizeEncoding(" L16 "));
        Assert.Equal(1000, MpvAes67OutputOptions.NormalizePacketTimeUs(1000));
        Assert.Equal(4000, MpvAes67OutputOptions.NormalizePacketTimeUs(4000));
        Assert.Equal(1000, MpvAes67OutputOptions.NormalizePacketTimeUs(2500));
        Assert.Equal(1000, MpvAes67OutputOptions.NormalizeSapIntervalMs(1000));
        Assert.Equal(300000, MpvAes67OutputOptions.NormalizeSapIntervalMs(300000));
        Assert.Equal(30000, MpvAes67OutputOptions.NormalizeSapIntervalMs(999));
        Assert.Equal(30000, MpvAes67OutputOptions.NormalizeSapIntervalMs(300001));
        Assert.Equal(100, MpvAes67OutputOptions.NormalizeLockTimeoutMs(100));
        Assert.Equal(120000, MpvAes67OutputOptions.NormalizeLockTimeoutMs(120000));
        Assert.Equal(8000, MpvAes67OutputOptions.NormalizeLockTimeoutMs(99));
        Assert.Equal(8000, MpvAes67OutputOptions.NormalizeLockTimeoutMs(120001));
        Assert.Equal(0, MpvAes67OutputOptions.NormalizeOutputDelayMs(0));
        Assert.Equal(5000, MpvAes67OutputOptions.NormalizeOutputDelayMs(5000));
        Assert.Equal(20, MpvAes67OutputOptions.NormalizeOutputDelayMs(-1));
        Assert.Equal(20, MpvAes67OutputOptions.NormalizeOutputDelayMs(5001));
        Assert.Equal(0, MpvAes67OutputOptions.NormalizePtpDomain(0));
        Assert.Equal(127, MpvAes67OutputOptions.NormalizePtpDomain(127));
        Assert.Equal(0, MpvAes67OutputOptions.NormalizePtpDomain(128));
        Assert.Equal(0, MpvAes67OutputOptions.NormalizePtpDomain(255));
        Assert.Equal(0, MpvAes67OutputOptions.NormalizePtpDomain(256));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("not-an-address")]
    [InlineData("192.168.1")]
    public void EnabledAes67RejectsMissingOrNonUnicastInterface(string value)
    {
        var settings = new AppSettings(AudioAes67Enabled: true, AudioAes67Interface: value);
        Assert.Throws<InvalidOperationException>(() => MpvAes67OutputOptions.BuildArguments(settings));
    }

    [Fact]
    public void DestinationAndPortNormalizeToSafeDefaults()
    {
        Assert.Equal("239.69.0.1", MpvAes67OutputOptions.NormalizeDestination("999.1.2.3"));
        Assert.Equal("192.168.1.99", MpvAes67OutputOptions.NormalizeDestination("192.168.1.99"));
        Assert.Equal(5004, MpvAes67OutputOptions.NormalizePort(0));
        Assert.Equal(5004, MpvAes67OutputOptions.NormalizePort(70000));
        Assert.Equal(5004, MpvAes67OutputOptions.NormalizePort(5067));
        Assert.Equal(5004, MpvAes67OutputOptions.NormalizePort(1023));
        Assert.Equal(5004, MpvAes67OutputOptions.NormalizePort(65535));
        Assert.Equal(65534, MpvAes67OutputOptions.NormalizePort(65534));
        Assert.Equal(5068, MpvAes67OutputOptions.NormalizePort(5068));
    }

    [Fact]
    public void SettingsRoundTripAndConflictingPassthroughIsDisabled()
    {
        var path = Path.Combine(_directory, "settings.json");
        var store = new AppSettingsStore(path);
        store.Save(new AppSettings(
            AudioAes67Enabled: true,
            AudioAes67Interface: "192.168.10.20",
            AudioAes67Destination: "239.69.1.2",
            AudioAes67Port: 5008,
            AudioAes67Sap: true,
            AudioAes67PayloadType: 104,
            AudioAes67Ttl: 8,
            AudioAes67Encoding: "l16",
            AudioAes67PacketTimeUs: 4000,
            AudioAes67SapIntervalMs: 5000,
            AudioAes67LockTimeoutMs: 1234,
            AudioAes67OutputDelayMs: 35,
            AudioAes67PtpDomain: 7,
            AudioPassthroughMode: "force",
            AudioSrcBypass: "direct"));

        var loaded = new AppSettingsStore(path).Load();

        Assert.True(loaded.AudioAes67Enabled);
        Assert.Equal("192.168.10.20", loaded.AudioAes67Interface);
        Assert.Equal("239.69.1.2", loaded.AudioAes67Destination);
        Assert.Equal(5008, loaded.AudioAes67Port);
        Assert.True(loaded.AudioAes67Sap);
        Assert.Equal(104, loaded.AudioAes67PayloadType);
        Assert.Equal(8, loaded.AudioAes67Ttl);
        Assert.Equal("l16", loaded.AudioAes67Encoding);
        Assert.Equal(4000, loaded.AudioAes67PacketTimeUs);
        Assert.Equal(5000, loaded.AudioAes67SapIntervalMs);
        Assert.Equal(1234, loaded.AudioAes67LockTimeoutMs);
        Assert.Equal(35, loaded.AudioAes67OutputDelayMs);
        Assert.Equal(7, loaded.AudioAes67PtpDomain);
        Assert.Equal("off", loaded.AudioPassthroughMode);
    }

    [Fact]
    public void InvalidStoredInterfaceFailsClosedInsteadOfEnablingAes67()
    {
        var path = Path.Combine(_directory, "invalid.json");
        var store = new AppSettingsStore(path);
        store.Save(new AppSettings(AudioAes67Enabled: true, AudioAes67Interface: "224.0.0.1"));

        var loaded = new AppSettingsStore(path).Load();

        Assert.False(loaded.AudioAes67Enabled);
        Assert.Equal(string.Empty, loaded.AudioAes67Interface);
    }

    [Fact]
    public void AdapterCatalogOffersOnlyActiveMulticastIpv4AndSortsVirtualLast()
    {
        var snapshots = new[]
        {
            new Aes67NetworkAdapterSnapshot("virtual", "Ethernet 3", "VirtualBox Host-Only Ethernet Adapter", NetworkInterfaceType.Ethernet, OperationalStatus.Up, true, ["192.168.56.1"]),
            new Aes67NetworkAdapterSnapshot("wired", "Ethernet", "Intel Ethernet Controller", NetworkInterfaceType.Ethernet, OperationalStatus.Up, true, ["192.168.63.94", "fe80::1"]),
            new Aes67NetworkAdapterSnapshot("down", "Ethernet 2", "Intel Ethernet Controller #2", NetworkInterfaceType.Ethernet, OperationalStatus.Down, true, ["192.168.63.95"]),
            new Aes67NetworkAdapterSnapshot("loopback", "Loopback", "Software Loopback", NetworkInterfaceType.Loopback, OperationalStatus.Up, true, ["127.0.0.1"]),
            new Aes67NetworkAdapterSnapshot("tunnel", "VPN", "Meta Tunnel", NetworkInterfaceType.Tunnel, OperationalStatus.Up, true, ["198.18.0.0"]),
            new Aes67NetworkAdapterSnapshot("nomulticast", "Point to Point", "PPP Adapter", NetworkInterfaceType.Ppp, OperationalStatus.Up, false, ["10.0.0.2"]),
            new Aes67NetworkAdapterSnapshot("duplicate", "Other", "Other", NetworkInterfaceType.Ethernet, OperationalStatus.Up, true, ["192.168.63.94", "not-an-ip"]),
        };

        var options = Aes67NetworkInterfaceCatalog.Build(snapshots);

        Assert.Collection(options,
            wired =>
            {
                Assert.Equal("192.168.63.94", wired.Ipv4Address);
                Assert.Equal("Ethernet — Intel Ethernet Controller — 192.168.63.94", wired.DisplayName);
                Assert.True(wired.IsAvailable);
            },
            saved => Assert.Equal("192.168.56.1", saved.Ipv4Address));
    }

    [Fact]
    public void AdapterCatalogIncludesDisplayableUnavailableSelection()
    {
        var saved = new Aes67NetworkInterfaceOption(string.Empty, "Saved adapter", string.Empty, "192.168.99.10", false);
        Assert.Equal("Saved adapter — 192.168.99.10", saved.DisplayName);
        Assert.False(saved.IsAvailable);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
