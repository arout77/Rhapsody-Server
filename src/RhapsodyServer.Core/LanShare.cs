using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RhapsodyServer.Core;

/// <summary>An address another device on the network can use to reach this computer.</summary>
public sealed record LanAddress(string Address, string Adapter);

/// <summary>
/// Opening a site from a phone on the same network. A shared site gets one extra port that listens on every network address
/// (plain HTTP: a phone doesn't trust the local certificates), and only private-network addresses are let in.
/// </summary>
public static class LanShare
{
    /// <summary>How many ports are reserved for shared sites (<see cref="Settings.SharePortStart"/> up).</summary>
    public const int PortCount = 100;
    public const string User = "dev";

    /// <summary>Who may connect to a shared port: this computer, home and office networks, link-local, and Tailscale-style 100.64/10 addresses. Never the internet.</summary>
    public static readonly string[] AllowedRanges =
    {
        "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "100.64.0.0/10"
    };

    /// <summary>One line for an htpasswd file, in the {SHA} form both Apache and nginx read.</summary>
    public static string HtpasswdLine(string user, string password) =>
        $"{user}:{{SHA}}{Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes(password)))}";

    /// <summary>A short password a person can read out or type on a phone: no look-alike characters.</summary>
    public static string NewPassword()
    {
        const string chars = "abcdefghjkmnpqrstuvwxyz23456789";
        var b = RandomNumberGenerator.GetBytes(8);
        return new string(b.Select(x => chars[x % chars.Length]).ToArray());
    }

    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    static readonly string[] VirtualAdapterHints = { "vethernet", "virtualbox", "vmware", "vmnet", "hyper-v", "wsl", "docker", "veth", "virbr", "br-", "loopback", "bluetooth", "pseudo" };

    /// <summary>
    /// The addresses this computer has on private networks, most likely first: adapters with a gateway (the real Wi-Fi or cable),
    /// then the rest, with virtual adapters (VirtualBox, WSL, Docker) and Tailscale last.
    /// </summary>
    public static IReadOnlyList<LanAddress> Addresses()
    {
        var found = new List<(LanAddress Addr, int Rank)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                var label = (nic.Name + " " + nic.Description).ToLowerInvariant();
                var virt = VirtualAdapterHints.Any(label.Contains);
                foreach (var u in props.UnicastAddresses)
                {
                    if (!IsPrivate(u.Address)) continue;
                    var tailscale = u.Address.GetAddressBytes()[0] == 100;
                    var rank = virt ? 3 : tailscale ? 2 : hasGateway ? 0 : 1;
                    found.Add((new LanAddress(u.Address.ToString(), nic.Name), rank));
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { }
        return found.OrderBy(x => x.Rank).Select(x => x.Addr).DistinctBy(x => x.Address).ToList();
    }

    /// <summary>The address to show first, or null when this computer isn't on a private network.</summary>
    public static string? BestAddress() => Addresses().FirstOrDefault()?.Address;

    /// <summary>Windows: lets the local network (not the internet) reach the shared ports. One administrator prompt, once.</summary>
    public static (string Exe, string[] Args, bool Elevate) FirewallCommand(int firstPort) =>
        ("netsh", new[]
        {
            "advfirewall", "firewall", "add", "rule", "name=Rhapsody Server shared sites", "dir=in", "action=allow", "protocol=TCP",
            $"localport={firstPort}-{firstPort + PortCount - 1}", "profile=any", "remoteip=LocalSubnet"
        }, true);

    public static string AllowedRangesList(string separator) => string.Join(separator, AllowedRanges);
}
