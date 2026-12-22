using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

[assembly: InternalsVisibleTo("Imageflow.Server.Tests")]

namespace Imageflow.Server.Storage.RemoteReader
{
    /// <summary>
    /// Validates IP addresses and hostnames against non-public / special-use IPv4 and IPv6 ranges (RFC 6890)
    /// to mitigate SSRF against loopback, LAN, link-local, cloud metadata, ULA, and IPv4-in-IPv6 addresses.
    /// </summary>
    internal static class RemoteIpValidator
    {
        public static bool IsPrivateOrReserved(IPAddress address)
        {
            if (address == null) return true;

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv4MappedToIPv6)
                {
                    return IsPrivateOrReserved(address.MapToIPv4());
                }

                var b = address.GetAddressBytes();
                if (b.Length != 16) return true;

                // Allow only IANA Global Unicast (2000::/3).
                // Automatically blocks ::/128, ::1/128, ::/96, ::ffff:0:0:0/96, 64:ff9b::/96,
                // 64:ff9b:1::/48, 100::/64, fc00::/7 (ULA + AWS IPv6 IMDS fd00:ec2::254),
                // fe80::/10, fec0::/10, ff00::/8, and all unassigned prefixes.
                if ((b[0] & 0xE0) != 0x20) return true;

                // Special-use sub-blocks within 2000::/3 (RFC 6890):
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return true; // Teredo
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x02 && b[4] == 0x00 && b[5] == 0x00) return true; // Benchmarking
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && ((b[3] & 0xF0) == 0x10 || (b[3] & 0xF0) == 0x20)) return true; // ORCHID/v2
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return true; // Documentation
                if (b[0] == 0x20 && b[1] == 0x02) return true; // 6to4

                return false;
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = address.GetAddressBytes();
                if (b.Length != 4) return true;

                if (b[0] == 0) return true; // 0.0.0.0/8
                if (b[0] == 10) return true; // 10.0.0.0/8
                if (b[0] == 100 && (b[1] & 0xC0) == 64) return true; // 100.64.0.0/10 CGNAT
                if (b[0] == 127) return true; // 127.0.0.0/8 loopback
                if (b[0] == 169 && b[1] == 254) return true; // 169.254.0.0/16 link-local / IMDS
                if (b[0] == 172 && (b[1] & 0xF0) == 16) return true; // 172.16.0.0/12
                if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true; // 192.0.0.0/24
                if (b[0] == 192 && b[1] == 0 && b[2] == 2) return true; // 192.0.2.0/24
                if (b[0] == 192 && b[1] == 168) return true; // 192.168.0.0/16
                if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true; // 198.18.0.0/15
                if (b[0] == 198 && b[1] == 51 && b[2] == 100) return true; // 198.51.100.0/24
                if (b[0] == 203 && b[1] == 0 && b[2] == 113) return true; // 203.0.113.0/24
                if (b[0] >= 224) return true; // multicast + reserved/broadcast

                return false;
            }

            return true;
        }

        public static bool IsPrivateIpLiteral(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return true;
            var host = uri.DnsSafeHost;
            if (string.IsNullOrEmpty(host)) return true;
            if (IPAddress.TryParse(host, out var ip))
            {
                return IsPrivateOrReserved(ip);
            }

            return false;
        }

        public static async Task<IPAddress[]> ResolveAndValidateAsync(
            string host,
            Func<string, CancellationToken, Task<IPAddress[]>> dnsResolver = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(host))
                throw new InvalidOperationException("Remote URI host is empty.");

            if (IPAddress.TryParse(host, out var literal))
            {
                if (IsPrivateOrReserved(literal))
                    throw new UnauthorizedAccessException($"Blocked request to private or reserved IP address: {literal}");
                return new[] { literal };
            }

            IPAddress[] addresses;
            if (dnsResolver != null)
            {
                addresses = await dnsResolver(host, cancellationToken).ConfigureAwait(false);
            }
            else
            {
#if NET6_0_OR_GREATER
                addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
#else
                addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
#endif
            }

            if (addresses == null || addresses.Length == 0)
                throw new InvalidOperationException($"DNS resolution returned no addresses for host: {host}");

            foreach (var ip in addresses)
            {
                if (IsPrivateOrReserved(ip))
                    throw new UnauthorizedAccessException($"Host '{host}' resolved to private or reserved IP address: {ip}");
            }

            return addresses;
        }
    }
}
