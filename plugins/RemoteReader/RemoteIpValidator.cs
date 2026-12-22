// Copyright (c) Imazen LLC.
// No part of this project, including this file, may be copied, modified,
// propagated, or distributed except as permitted in COPYRIGHT.txt.
// Licensed under the GNU Affero General Public License, Version 3.0.
// Commercial licenses available at http://imageresizing.net/
using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

[assembly: InternalsVisibleTo("ImageResizer.ProviderTests")]

namespace ImageResizer.Plugins.RemoteReader
{
    /// <summary>
    ///     Validates IP addresses and hostnames against non-public / special-use IPv4 and IPv6 ranges (RFC 6890)
    ///     to mitigate SSRF against loopback, LAN, link-local, cloud metadata, ULA, and IPv4-in-IPv6 addresses.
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
                if ((b[0] & 0xE0) != 0x20) return true;

                // Exclude special-use sub-blocks within 2000::/3 (RFC 6890):
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return true; // Teredo
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x02 && b[4] == 0x00 && b[5] == 0x00) return true; // Benchmarking
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && ((b[3] & 0xF0) == 0x10 || (b[3] & 0xF0) == 0x20)) return true; // ORCHID/ORCHIDv2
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
                if (b[0] == 100 && (b[1] & 0xC0) == 64) return true; // 100.64.0.0/10
                if (b[0] == 127) return true; // 127.0.0.0/8
                if (b[0] == 169 && b[1] == 254) return true; // 169.254.0.0/16
                if (b[0] == 172 && (b[1] & 0xF0) == 16) return true; // 172.16.0.0/12
                if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true; // 192.0.0.0/24
                if (b[0] == 192 && b[1] == 0 && b[2] == 2) return true; // 192.0.2.0/24
                if (b[0] == 192 && b[1] == 168) return true; // 192.168.0.0/16
                if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true; // 198.18.0.0/15
                if (b[0] == 198 && b[1] == 51 && b[2] == 100) return true; // 198.51.100.0/24
                if (b[0] == 203 && b[1] == 0 && b[2] == 113) return true; // 203.0.113.0/24
                if (b[0] >= 224) return true; // 224.0.0.0/4 multicast + 240.0.0.0/4 reserved/broadcast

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

        public static void EnsurePublicHost(Uri uri, Func<string, IPAddress[]> dnsResolver, Action<string> onBlocked)
        {
            if (uri == null || !uri.IsAbsoluteUri)
            {
                onBlocked("Invalid URI.");
                return;
            }

            var host = uri.DnsSafeHost;
            if (string.IsNullOrEmpty(host))
            {
                onBlocked("Empty host.");
                return;
            }

            if (IPAddress.TryParse(host, out var literal))
            {
                if (IsPrivateOrReserved(literal))
                {
                    onBlocked("IP address is private or reserved: " + literal);
                }

                return;
            }

            IPAddress[] addresses;
            try
            {
                addresses = (dnsResolver ?? Dns.GetHostAddresses)(host);
            }
            catch (SocketException ex)
            {
                throw new WebException("Could not resolve host: " + host, ex, WebExceptionStatus.NameResolutionFailure, null);
            }

            if (addresses == null || addresses.Length == 0)
            {
                throw new WebException("No IP addresses resolved for host: " + host, WebExceptionStatus.NameResolutionFailure);
            }

            foreach (var ip in addresses)
            {
                if (IsPrivateOrReserved(ip))
                {
                    onBlocked("Host '" + host + "' resolved to private or reserved IP address: " + ip);
                    return;
                }
            }
        }

        public static async Task EnsurePublicHostAsync(Uri uri, Func<string, Task<IPAddress[]>> dnsResolver, Action<string> onBlocked)
        {
            if (uri == null || !uri.IsAbsoluteUri)
            {
                onBlocked("Invalid URI.");
                return;
            }

            var host = uri.DnsSafeHost;
            if (string.IsNullOrEmpty(host))
            {
                onBlocked("Empty host.");
                return;
            }

            if (IPAddress.TryParse(host, out var literal))
            {
                if (IsPrivateOrReserved(literal))
                {
                    onBlocked("IP address is private or reserved: " + literal);
                }

                return;
            }

            IPAddress[] addresses;
            try
            {
                addresses = await (dnsResolver ?? Dns.GetHostAddressesAsync)(host).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                throw new WebException("Could not resolve host: " + host, ex, WebExceptionStatus.NameResolutionFailure, null);
            }

            if (addresses == null || addresses.Length == 0)
            {
                throw new WebException("No IP addresses resolved for host: " + host, WebExceptionStatus.NameResolutionFailure);
            }

            foreach (var ip in addresses)
            {
                if (IsPrivateOrReserved(ip))
                {
                    onBlocked("Host '" + host + "' resolved to private or reserved IP address: " + ip);
                    return;
                }
            }
        }
    }
}
