using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace MiruPlay.Windows.Services;

/// <summary>
/// Maps MiruPlay's AES67 settings to the custom ao=aes67 driver. This mapper
/// never falls back to WASAPI or ao_null: enabling AES67 requires an explicit
/// local interface and the embedded runtime must provide the driver.
/// </summary>
public static class MpvAes67OutputOptions
{
    public const string DefaultDestination = "239.69.0.1";
    public const int DefaultPort = 5004;
    public const int DefaultOutputDelayMs = 20;
    public const int DefaultPayloadType = 97;
    public const int DefaultTtl = 32;
    public const string DefaultEncoding = "l24";
    public const int DefaultPacketTimeUs = 1000;
    public const int DefaultSapIntervalMs = 30000;
    public const int DefaultLockTimeoutMs = 8000;
    public const int DefaultPtpDomain = 0;

    public static string NormalizeInterface(string? value) =>
        TryParseAddress(value, out var address) && IsUsableInterface(address) ? address.ToString() : string.Empty;

    public static string NormalizeDestination(string? value) =>
        TryParseAddress(value, out var address) && IsUsableDestination(address) ? address.ToString() : DefaultDestination;

    // aes67-tx reserves an even RTP media port and optionally port+1 for RTCP.
    // u16::MAX cannot be represented as a valid even base port in that scheme.
    public static int NormalizePort(int value) => value is >= 1024 and <= 65534 && value % 2 == 0 ? value : DefaultPort;

    public static int NormalizePayloadType(int value) => value is >= 96 and <= 127 ? value : DefaultPayloadType;
    public static int NormalizeTtl(int value) => value is >= 1 and <= 255 ? value : DefaultTtl;
    public static string NormalizeEncoding(string? value) => string.Equals(value?.Trim(), "l16", StringComparison.OrdinalIgnoreCase) ? "l16" : DefaultEncoding;
    public static int NormalizePacketTimeUs(int value) => value is 1000 or 4000 ? value : DefaultPacketTimeUs;
    public static int NormalizeSapIntervalMs(int value) => value is >= 1000 and <= 300000 ? value : DefaultSapIntervalMs;
    public static int NormalizeLockTimeoutMs(int value) => value is >= 100 and <= 120000 ? value : DefaultLockTimeoutMs;
    public static int NormalizeOutputDelayMs(int value) => value is >= 0 and <= 5000 ? value : DefaultOutputDelayMs;
    // aes67-tx enforces AES67-2023 Annex A Table A.1's 0..=127 domain range.
    public static int NormalizePtpDomain(int value) => value is >= 0 and <= 127 ? value : DefaultPtpDomain;

    public static IReadOnlyList<string> BuildArguments(AppSettings settings)
    {
        if (!settings.AudioAes67Enabled) return [];
        var iface = NormalizeInterface(settings.AudioAes67Interface);
        if (iface.Length == 0)
            throw new InvalidOperationException(AppStrings.Get("playback.aes67InterfaceInvalid"));
        if (!TryParseAddress(settings.AudioAes67Destination, out var destination) || !IsUsableDestination(destination))
            throw new InvalidOperationException(AppStrings.Get("playback.aes67DestinationInvalid"));
        var port = NormalizePort(settings.AudioAes67Port);
        return
        [
            "--ao=aes67",
            $"--ao-aes67-interface={iface}",
            $"--ao-aes67-destination={destination}",
            $"--ao-aes67-port={port.ToString(CultureInfo.InvariantCulture)}",
            $"--ao-aes67-sap={(settings.AudioAes67Sap ? "yes" : "no")}",
            $"--ao-aes67-ttl={NormalizeTtl(settings.AudioAes67Ttl).ToString(CultureInfo.InvariantCulture)}",
            $"--ao-aes67-encoding={NormalizeEncoding(settings.AudioAes67Encoding)}",
            $"--ao-aes67-packet-time-us={NormalizePacketTimeUs(settings.AudioAes67PacketTimeUs).ToString(CultureInfo.InvariantCulture)}",
            $"--ao-aes67-sap-interval-ms={NormalizeSapIntervalMs(settings.AudioAes67SapIntervalMs).ToString(CultureInfo.InvariantCulture)}",
            $"--ao-aes67-lock-timeout-ms={NormalizeLockTimeoutMs(settings.AudioAes67LockTimeoutMs).ToString(CultureInfo.InvariantCulture)}",
            $"--ao-aes67-output-delay-ms={NormalizeOutputDelayMs(settings.AudioAes67OutputDelayMs).ToString(CultureInfo.InvariantCulture)}",
            $"--ao-aes67-ptp-domain={NormalizePtpDomain(settings.AudioAes67PtpDomain).ToString(CultureInfo.InvariantCulture)}",
            $"--ao-aes67-payload-type={NormalizePayloadType(settings.AudioAes67PayloadType).ToString(CultureInfo.InvariantCulture)}",
        ];
    }

    private static bool TryParseAddress(string? value, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (!IPAddress.TryParse(text, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
            return false;
        // Require the canonical dotted-quad spelling instead of shorthand or hex forms.
        if (!string.Equals(parsed.ToString(), text, StringComparison.Ordinal)) return false;
        address = parsed;
        return true;
    }

    private static bool IsUsableInterface(IPAddress address) =>
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.Broadcast) &&
        address.GetAddressBytes()[0] is not (>= 224 and <= 239);

    private static bool IsUsableDestination(IPAddress address) =>
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.Broadcast);
}
