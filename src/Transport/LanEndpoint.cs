using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace BetterConnection.Transport;

public static class LanEndpoint
{
    public const ushort DefaultPort = 25565;
    public const ushort LegacyPort = 33771;
    public const string AutomaticBindAddress = "0.0.0.0";
    public const string LoopbackAddress = "127.0.0.1";

    public static bool TryResolveBindAddress(string? value, IEnumerable<string> localAddresses, out string address)
    {
        address = string.IsNullOrEmpty(value) ? AutomaticBindAddress : value;
        return address == AutomaticBindAddress || address == LoopbackAddress ||
            (IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
             localAddresses.Contains(address, StringComparer.Ordinal));
    }

    public static bool TryParsePort(string text, out ushort port) =>
        ushort.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port != 0;

    public static bool IsIPv4Literal(string address) =>
        IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;

    public static async Task<string?> ResolveIPv4Async(string hostname)
    {
        try
        {
            return (await Dns.GetHostAddressesAsync(hostname).ConfigureAwait(false)).FirstOrDefault(IsJoinAddress)?.ToString();
        }
        catch (SocketException)
        {
            return null;
        }
    }

    public static bool TryParse(string text, out string host, out ushort port)
    {
        host = text.Trim();
        port = DefaultPort;
        int separator = host.IndexOf(':');
        if (separator >= 0)
        {
            if (!TryParsePort(host.Substring(separator + 1), out port)) return false;
            host = host.Substring(0, separator).Trim();
        }

        if (IPAddress.TryParse(host, out var address))
            return IsJoinAddress(address);

        // Do not mistake an invalid numeric address for a hostname.
        return host.Trim('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '.').Length != 0 &&
            Uri.CheckHostName(host) == UriHostNameType.Dns;
    }

    private static bool IsJoinAddress(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork &&
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.Broadcast);
}
