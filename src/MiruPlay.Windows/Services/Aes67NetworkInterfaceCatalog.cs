using System.Net.NetworkInformation;

namespace MiruPlay.Windows.Services;

/// <summary>One active IPv4 address on a network adapter, as shown to the user.</summary>
public sealed record Aes67NetworkInterfaceOption(
    string Id,
    string Name,
    string Description,
    string Ipv4Address,
    bool IsAvailable = true)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Description) || Description == Name
        ? $"{Name} — {Ipv4Address}"
        : $"{Name} — {Description} — {Ipv4Address}";

    public override string ToString() => DisplayName;
}

/// <summary>Plain snapshot used by the pure selection/filter logic.</summary>
public sealed record Aes67NetworkAdapterSnapshot(
    string Id,
    string Name,
    string Description,
    NetworkInterfaceType Type,
    OperationalStatus Status,
    bool SupportsMulticast,
    IReadOnlyList<string> Ipv4Addresses);

/// <summary>
/// Enumerates usable local IPv4 addresses. The UI never asks the user to type
/// an address: it picks one of these entries. Virtual adapters stay visible
/// because lab setups may intentionally use them, but are sorted after physical
/// wired/wireless adapters.
/// </summary>
public static class Aes67NetworkInterfaceCatalog
{
    public static IReadOnlyList<Aes67NetworkInterfaceOption> GetAvailable()
    {
        try
        {
            var snapshots = NetworkInterface.GetAllNetworkInterfaces().Select(interfaceInfo =>
            {
                string[] addresses = [];
                try
                {
                    addresses = interfaceInfo.GetIPProperties().UnicastAddresses
                        .Where(address => address.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        .Select(address => address.Address.ToString())
                        .ToArray();
                }
                catch (NetworkInformationException) { }
                return new Aes67NetworkAdapterSnapshot(
                    interfaceInfo.Id,
                    interfaceInfo.Name,
                    interfaceInfo.Description,
                    interfaceInfo.NetworkInterfaceType,
                    interfaceInfo.OperationalStatus,
                    interfaceInfo.SupportsMulticast,
                    addresses);
            });
            return Build(snapshots);
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<Aes67NetworkInterfaceOption> Build(IEnumerable<Aes67NetworkAdapterSnapshot> adapters)
    {
        return adapters
            .Where(adapter => adapter.Status == OperationalStatus.Up && adapter.SupportsMulticast &&
                adapter.Type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .SelectMany(adapter => adapter.Ipv4Addresses.Select(address => (adapter, address)))
            .Select(item =>
            {
                var normalized = MpvAes67OutputOptions.NormalizeInterface(item.address);
                return normalized.Length == 0 ? null : new Aes67NetworkInterfaceOption(
                    item.adapter.Id, item.adapter.Name, item.adapter.Description, normalized);
            })
            .Where(option => option is not null)
            .Select(option => option!)
            .DistinctBy(option => option.Ipv4Address, StringComparer.OrdinalIgnoreCase)
            .OrderBy(option => LooksVirtual(option.Description) ? 1 : 0)
            .ThenBy(option => option.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(option => option.Ipv4Address, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool LooksVirtual(string description)
    {
        string[] markers = ["virtual", "host-only", "hyper-v", "vmware", "vbox", "tap-", "tun", "vpn", "wireguard", "tailscale", "meta tunnel", "loopback"];
        return markers.Any(marker => description.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }
}
