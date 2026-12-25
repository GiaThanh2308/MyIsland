using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Enforces network binding rules: only 127.0.0.1 or a user-configured Tailscale IP (100.64.0.0/10
/// or fd7a:115c:a1e0::/48), never 0.0.0.0/::, never port 47821 (Notifications HTTP), and never
/// exposing internal named pipes.
/// </summary>
public static class RemoteNetworkGuard
{
    public const int DefaultPort = 47831;
    public const int ForbiddenNotificationsPort = 47821;

    public static readonly IReadOnlySet<string> ForbiddenPipeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "MyIsland.Agents",
        "MyIsland.Notify",
        "MyIsland.Consumer",
        "MyIsland.Debug",
    };

    public static bool IsTailscaleAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            // Tailscale IPv4 CGNAT range: 100.64.0.0/10 (100.64.x.y - 100.127.x.y)
            return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            // Tailscale ULA prefix: fd7a:115c:a1e0::/48
            return b[0] == 0xFD && b[1] == 0x7A && b[2] == 0x11 && b[3] == 0x5C && b[4] == 0xA1 && b[5] == 0xE0;
        }
        return false;
    }

    public static bool TryValidateBind(string? rawAddress, int port, out IPAddress address, out string reason)
    {
        address = IPAddress.Loopback;
        reason = "";

        if (port == ForbiddenNotificationsPort)
        {
            reason = $"Port {ForbiddenNotificationsPort} is reserved for local Notifications HTTP and cannot be used.";
            return false;
        }
        if (port != 0 && (port < 1024 || port > 65535))
        {
            reason = "Port must be between 1024 and 65535 (or 0 for ephemeral).";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawAddress) || string.Equals(rawAddress.Trim(), "localhost", StringComparison.OrdinalIgnoreCase))
        {
            address = IPAddress.Loopback;
            return true;
        }

        if (!IPAddress.TryParse(rawAddress.Trim(), out var parsed))
        {
            reason = "Bind address must be 127.0.0.1 or a valid Tailscale IP.";
            return false;
        }

        if (parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any))
        {
            reason = "Wildcard bind (0.0.0.0 or ::) is forbidden. Bind 127.0.0.1 or a specific Tailscale IP.";
            return false;
        }

        if (parsed.Equals(IPAddress.Loopback) || IsTailscaleAddress(parsed))
        {
            address = parsed;
            return true;
        }

        reason = "Only 127.0.0.1 or a Tailscale IP (100.64.0.0/10 / fd7a:115c:a1e0::/48) is allowed.";
        return false;
    }

    /// <summary>Discovers local Tailscale IP addresses without launching any external process.</summary>
    public static IReadOnlyList<string> DetectTailscaleIps()
    {
        var found = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (IsTailscaleAddress(ua.Address))
                    {
                        var text = ua.Address.ToString();
                        if (!found.Contains(text, StringComparer.OrdinalIgnoreCase))
                            found.Add(text);
                    }
                }
            }
        }
        catch { }
        return found;
    }

    public static bool IsAllowedHostHeader(string? hostHeader, IReadOnlySet<string> allowedHosts)
    {
        if (string.IsNullOrWhiteSpace(hostHeader)) return false;
        var host = ExtractHost(hostHeader.Trim());
        if (string.IsNullOrEmpty(host)) return false;
        return allowedHosts.Contains(host);
    }

    public static bool IsAllowedOriginHeader(string? originHeader, IReadOnlySet<string> allowedHosts)
    {
        if (string.IsNullOrWhiteSpace(originHeader)) return true; // non-browser clients omit Origin
        if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        return allowedHosts.Contains(uri.Host.Trim('[', ']'));
    }

    static string ExtractHost(string hostHeader)
    {
        if (hostHeader.StartsWith('['))
        {
            var close = hostHeader.IndexOf(']');
            return close > 1 ? hostHeader[1..close] : "";
        }
        var colon = hostHeader.LastIndexOf(':');
        return colon > 0 ? hostHeader[..colon] : hostHeader;
    }
}
