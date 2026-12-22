// Copyright (c) Imazen LLC.
// No part of this project, including this file, may be copied, modified,
// propagated, or distributed except as permitted in COPYRIGHT.txt.
// Licensed under the GNU Affero General Public License, Version 3.0.
// Commercial licenses available at http://imageresizing.net/
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace ImageResizer.Plugins.RemoteReader {
    /// <summary>
    /// Validates IP addresses and hostnames against non-public / special-use IPv4 and IPv6 ranges (RFC 6890)
    /// to mitigate SSRF against loopback, LAN, link-local, cloud metadata, ULA, and IPv4-in-IPv6 addresses.
    /// </summary>
    internal static class RemoteIpValidator {
        /// <summary>
        /// Returns true if <paramref name="address"/> falls within a non-public, loopback, link-local,
        /// private LAN, CGNAT, cloud metadata, multicast, documentation, or reserved range.
        /// </summary>
        public static bool IsPrivateOrReserved(IPAddress address) {
            if (address == null) return true;

            if (address.AddressFamily == AddressFamily.InterNetworkV6) {
                if (address.IsIPv4MappedToIPv6) {
                    return IsPrivateOrReserved(address.MapToIPv4());
                }

                byte[] b = address.GetAddressBytes();
                if (b.Length != 16) return true;

                // Allow only IANA Global Unicast (2000::/3).
                // This automatically blocks ::/128, ::1/128, ::/96 (IPv4-compatible),
                // ::ffff:0:0:0/96 (IPv4-translated), 64:ff9b::/96 & 64:ff9b:1::/48 (NAT64),
                // 100::/64 (discard), fc00::/7 (ULA + AWS IPv6 IMDS fd00:ec2::254),
                // fe80::/10 (link-local), fec0::/10 (site-local), ff00::/8 (multicast),
                // and all unassigned prefixes outside 2000::/3.
                if ((b[0] & 0xE0) != 0x20) return true;

                // Exclude special-use sub-blocks within 2000::/3 (RFC 6890):
                // 2001:0000::/32 (Teredo)
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return true;
                // 2001:0002::/48 (Benchmarking, RFC 5180)
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x02 && b[4] == 0x00 && b[5] == 0x00) return true;
                // 2001:0010::/28 (ORCHID) and 2001:0020::/28 (ORCHIDv2)
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && ((b[3] & 0xF0) == 0x10 || (b[3] & 0xF0) == 0x20)) return true;
                // 2001:0db8::/32 (Documentation, RFC 3849)
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return true;
                // 2002::/16 (6to4, RFC 3056 / deprecated RFC 7526 — embeds arbitrary IPv4)
                if (b[0] == 0x20 && b[1] == 0x02) return true;

                return false;
            }

            if (address.AddressFamily == AddressFamily.InterNetwork) {
                byte[] b = address.GetAddressBytes();
                if (b.Length != 4) return true;

                // 0.0.0.0/8 ("this network")
                if (b[0] == 0) return true;
                // 10.0.0.0/8 (RFC 1918 private)
                if (b[0] == 10) return true;
                // 100.64.0.0/10 (RFC 6598 CGNAT / shared address space)
                if (b[0] == 100 && (b[1] & 0xC0) == 64) return true;
                // 127.0.0.0/8 (loopback)
                if (b[0] == 127) return true;
                // 169.254.0.0/16 (link-local & cloud IMDS 169.254.169.254 / ECS 169.254.170.2)
                if (b[0] == 169 && b[1] == 254) return true;
                // 172.16.0.0/12 (RFC 1918 private)
                if (b[0] == 172 && (b[1] & 0xF0) == 16) return true;
                // 192.0.0.0/24 (IETF protocol assignments)
                if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true;
                // 192.0.2.0/24 (TEST-NET-1)
                if (b[0] == 192 && b[1] == 0 && b[2] == 2) return true;
                // 192.168.0.0/16 (RFC 1918 private)
                if (b[0] == 192 && b[1] == 168) return true;
                // 198.18.0.0/15 (Benchmarking)
                if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;
                // 198.51.100.0/24 (TEST-NET-2)
                if (b[0] == 198 && b[1] == 51 && b[2] == 100) return true;
                // 203.0.113.0/24 (TEST-NET-3)
                if (b[0] == 203 && b[1] == 0 && b[2] == 113) return true;
                // 224.0.0.0/4 (multicast) and 240.0.0.0/4 (reserved / broadcast 255.255.255.255)
                if (b[0] >= 224) return true;

                return false;
            }

            // Unknown address family: fail closed
            return true;
        }

        /// <summary>
        /// Checks only IP literals (no DNS lookup). Returns true if <paramref name="uri"/>'s host
        /// is an IP literal that falls in a private/reserved range.
        /// </summary>
        public static bool IsPrivateIpLiteral(Uri uri) {
            if (uri == null || !uri.IsAbsoluteUri) return true;
            string host = uri.DnsSafeHost;
            if (string.IsNullOrEmpty(host)) return true;
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) {
                return IsPrivateOrReserved(ip);
            }
            return false;
        }

        /// <summary>
        /// Validates that <paramref name="uri"/>'s host is not a private/reserved IP literal and does not
        /// resolve to any private/reserved IP address. Throws <paramref name="onBlocked"/> if blocked,
        /// or <see cref="WebException"/> on DNS resolution failure.
        /// </summary>
        public static void EnsurePublicHost(Uri uri, Func<string, IPAddress[]> dnsResolver, Action<string> onBlocked) {
            if (uri == null || !uri.IsAbsoluteUri) {
                onBlocked("Invalid URI.");
                return;
            }

            string host = uri.DnsSafeHost;
            if (string.IsNullOrEmpty(host)) {
                onBlocked("Empty host.");
                return;
            }

            IPAddress literal;
            if (IPAddress.TryParse(host, out literal)) {
                if (IsPrivateOrReserved(literal)) {
                    onBlocked("IP address is private or reserved: " + literal);
                }
                return;
            }

            IPAddress[] addresses;
            try {
                addresses = (dnsResolver ?? Dns.GetHostAddresses)(host);
            } catch (SocketException ex) {
                throw new WebException("Could not resolve host: " + host, ex, WebExceptionStatus.NameResolutionFailure, null);
            }

            if (addresses == null || addresses.Length == 0) {
                throw new WebException("No IP addresses resolved for host: " + host, WebExceptionStatus.NameResolutionFailure);
            }

            foreach (IPAddress ip in addresses) {
                if (IsPrivateOrReserved(ip)) {
                    onBlocked("Host '" + host + "' resolved to private or reserved IP address: " + ip);
                    return;
                }
            }
        }

        /// <summary>
        /// Async counterpart of <see cref="EnsurePublicHost"/>.
        /// </summary>
        public static async Task EnsurePublicHostAsync(Uri uri, Func<string, Task<IPAddress[]>> dnsResolver, Action<string> onBlocked) {
            if (uri == null || !uri.IsAbsoluteUri) {
                onBlocked("Invalid URI.");
                return;
            }

            string host = uri.DnsSafeHost;
            if (string.IsNullOrEmpty(host)) {
                onBlocked("Empty host.");
                return;
            }

            IPAddress literal;
            if (IPAddress.TryParse(host, out literal)) {
                if (IsPrivateOrReserved(literal)) {
                    onBlocked("IP address is private or reserved: " + literal);
                }
                return;
            }

            IPAddress[] addresses;
            try {
                addresses = await (dnsResolver ?? Dns.GetHostAddressesAsync)(host).ConfigureAwait(false);
            } catch (SocketException ex) {
                throw new WebException("Could not resolve host: " + host, ex, WebExceptionStatus.NameResolutionFailure, null);
            }

            if (addresses == null || addresses.Length == 0) {
                throw new WebException("No IP addresses resolved for host: " + host, WebExceptionStatus.NameResolutionFailure);
            }

            foreach (IPAddress ip in addresses) {
                if (IsPrivateOrReserved(ip)) {
                    onBlocked("Host '" + host + "' resolved to private or reserved IP address: " + ip);
                    return;
                }
            }
        }
    }
}
