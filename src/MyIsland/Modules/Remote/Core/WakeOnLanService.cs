using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Pure Wake-on-LAN UDP magic packet builder and sender (6x 0xFF + 16x MAC).
/// Validates MAC, IPv4 broadcast address, and UDP port strictly without invoking any shell.
/// Zero WPF dependency.
/// </summary>
public sealed class WakeOnLanService
{
    public const int DefaultPort = 9;
    public const int MagicPacketLength = 6 + (16 * 6); // 102 bytes

    readonly Func<byte[], IPEndPoint, CancellationToken, Task> _sender;

    public WakeOnLanService(Func<byte[], IPEndPoint, CancellationToken, Task>? sender = null)
    {
        _sender = sender ?? SendUdpAsync;
    }

    public static bool TryParseMac(string? raw, out byte[] mac, out string canonical, out string reason)
    {
        mac = [];
        canonical = "";
        reason = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            reason = "MAC address is required.";
            return false;
        }

        var cleaned = raw.Trim();
        var sep = cleaned.Contains(':') ? ':' : cleaned.Contains('-') ? '-' : '\0';
        string hex;
        if (sep != '\0')
        {
            var parts = cleaned.Split(sep);
            if (parts.Length != 6 || parts.Any(p => p.Length != 2))
            {
                reason = "MAC address must contain 6 hex octets (e.g. AA:BB:CC:DD:EE:FF).";
                return false;
            }
            hex = string.Concat(parts);
        }
        else
        {
            hex = cleaned;
        }

        if (hex.Length != 12)
        {
            reason = "MAC address must be 12 hex digits.";
            return false;
        }

        var bytes = new byte[6];
        for (var i = 0; i < 6; i++)
        {
            if (!byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
            {
                reason = "MAC address contains non-hex characters.";
                return false;
            }
        }

        // Reject all-zero or broadcast MACs.
        if (bytes.All(b => b == 0x00) || bytes.All(b => b == 0xFF))
        {
            reason = "MAC address cannot be all zeroes or broadcast.";
            return false;
        }

        mac = bytes;
        canonical = string.Join(':', bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        return true;
    }

    public static byte[] BuildMagicPacket(ReadOnlySpan<byte> mac)
    {
        if (mac.Length != 6)
            throw new ArgumentException("MAC address must be exactly 6 bytes.", nameof(mac));

        var packet = new byte[MagicPacketLength];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (var i = 0; i < 16; i++)
            mac.CopyTo(packet.AsSpan(6 + (i * 6), 6));
        return packet;
    }

    public static bool TryValidateBroadcastEndpoint(string? rawAddress, int? rawPort, out IPEndPoint endpoint, out string reason)
    {
        endpoint = new IPEndPoint(IPAddress.Broadcast, DefaultPort);
        reason = "";

        var port = rawPort ?? DefaultPort;
        if (port is not (7 or 9) && (port < 1024 || port > 65535))
        {
            reason = "WoL port must be 7, 9, or 1024-65535.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            endpoint = new IPEndPoint(IPAddress.Broadcast, port);
            return true;
        }

        if (!IPAddress.TryParse(rawAddress.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            reason = "WoL broadcast address must be a valid IPv4 address.";
            return false;
        }

        if (!ip.Equals(IPAddress.Broadcast) && !IsPrivateOrLinkLocalIpv4(ip))
        {
            reason = "WoL target must be 255.255.255.255 or a private LAN IPv4 broadcast address.";
            return false;
        }

        endpoint = new IPEndPoint(ip, port);
        return true;
    }

    public async Task<WakeOnLanResponse> SendAsync(WakeOnLanRequest req, RemoteHostCommandQueue? commandQueue = null, CancellationToken ct = default)
    {
        if (!TryParseMac(req.MacAddress, out var mac, out var canonicalMac, out var macErr))
            throw new RemoteApiException(RemoteErrorCodes.Unprocessable, macErr);

        if (!TryValidateBroadcastEndpoint(req.BroadcastAddress, req.Port, out var endpoint, out var epErr))
            throw new RemoteApiException(RemoteErrorCodes.Unprocessable, epErr);

        var packet = BuildMagicPacket(mac);
        await _sender(packet, endpoint, ct);

        string? cmdId = null;
        if (commandQueue is not null)
        {
            var cmd = commandQueue.Enqueue(RemoteHostCommandKinds.WakeOnLan, targetMac: canonicalMac);
            commandQueue.MarkCompleted(cmd.CommandId);
            cmdId = cmd.CommandId;
        }

        return new WakeOnLanResponse(RemoteJson.SchemaVersion, Sent: true, canonicalMac, endpoint.ToString(), cmdId);
    }

    static bool IsPrivateOrLinkLocalIpv4(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        if (b[0] == 169 && b[1] == 254) return true;
        if (b[0] == 127) return true;
        return false;
    }

    static async Task SendUdpAsync(byte[] packet, IPEndPoint endpoint, CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        await udp.SendAsync(packet, endpoint, ct);
    }
}
