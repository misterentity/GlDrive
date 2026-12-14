using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace GlDrive.Services.Remote;

internal sealed record RemoteOptions(bool Enabled=false, int Port=8757, string? LanAddress=null,
    string[]? CustomEndpoints=null, int UnlockMinutes=5);
internal sealed record BindingAddress(IPAddress Address, IPNetwork Sources)
{
    public string Url(int port) => $"ws://{new IPEndPoint(Address,port)}/remote";
    internal static readonly IPNetwork[] Tail = [IPNetwork.Parse("100.64.0.0/10"), IPNetwork.Parse("fd7a:115c:a1e0::/48")];
    internal static readonly IPNetwork[] Lan = [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("169.254.0.0/16")];
    private static readonly IPNetwork[] Private = [.. Tail, .. Lan, IPNetwork.Parse("fc00::/7")];
    internal static BindingAddress Custom(string pair)
    {
        var parts = pair.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) ||
            !IPNetwork.TryParse(parts[1], out var range) || ip.IsIPv4MappedToIPv6 ||
            ip.AddressFamily != range.BaseAddress.AddressFamily || !Private.Any(n => n.Contains(ip)) ||
            !Private.Any(n => n.Contains(range.BaseAddress) && n.PrefixLength <= range.PrefixLength))
            throw new ArgumentException("Use a private local address and private source CIDR, separated by a space.");
        return new(ip, range);
    }
    internal static IEnumerable<(IPAddress Ip, int Prefix, bool Tailscale)> Interfaces()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var tail = nic.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
                || nic.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);
            foreach (var entry in nic.GetIPProperties().UnicastAddresses)
                if (Private.Any(n => n.Contains(entry.Address))) yield return (entry.Address, entry.PrefixLength, tail);
        }
    }
    internal static List<BindingAddress> Resolve(RemoteOptions options)
    {
        if (options.Port is < 1 or > 65535 || options.UnlockMinutes is < 0 or > 15)
            throw new ArgumentOutOfRangeException(nameof(options));
        var custom = (options.CustomEndpoints ?? []).Select(Custom).ToList();
        if (custom.Count > 8 || custom.Select(c => c.Address).Distinct().Count() != custom.Count)
            throw new ArgumentException("Use at most eight distinct custom addresses.");
        if (options.LanAddress != null && (!IPAddress.TryParse(options.LanAddress, out var lan) ||
            !Lan.Any(n => n.Contains(lan)) || lan.IsIPv4MappedToIPv6)) throw new ArgumentException("Select a private LAN address.");
        var result = new List<BindingAddress>();
        foreach (var (ip, prefix, tail) in Interfaces())
        {
            if (custom.FirstOrDefault(b => b.Address.Equals(ip)) is { } selected) result.Add(selected);
            else if (tail && Tail.Any(n => n.Contains(ip))) result.Add(new(ip, Tail.First(n => n.Contains(ip))));
            else if (ip.ToString() == options.LanAddress)
            {
                var allowed = Lan.First(n => n.Contains(ip));
                var bits = Math.Max(allowed.PrefixLength, prefix);
                var bytes = ip.GetAddressBytes();
                for (int i = bits; i < 32; i++) bytes[i / 8] &= (byte)~(128 >> (i % 8));
                result.Add(new(ip, new IPNetwork(new IPAddress(bytes), bits)));
            }
        }
        return result.DistinctBy(b => b.Address).ToList();
    }
}
