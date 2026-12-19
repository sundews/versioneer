// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NetworkAddresses.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Http;

using System;
using System.Net;
using System.Net.Sockets;

/// <summary>
/// Classifies the addresses a host resolves to, for the fetch guard (ADR 0016): the server connects only to public
/// addresses unless private addresses are allowed.
/// </summary>
public static class NetworkAddresses
{
    /// <summary>
    /// Gets a value indicating whether an address is public: not loopback, private, link-local, carrier-grade NAT,
    /// unique-local, multicast, unspecified, broadcast, reserved or documentation. IPv4-mapped IPv6 addresses, and the
    /// IPv4 addresses embedded in NAT64 and 6to4 addresses, are checked as IPv4.
    /// </summary>
    /// <param name="address">The address.</param>
    /// <returns><c>true</c> if the server may connect to it with private addresses refused.</returns>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicIPv4(address.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => IsPublicIPv6(address.GetAddressBytes()),
            _ => false,
        };
    }

    /// <summary>Gets a value indicating whether a URL's host is <c>localhost</c> or a loopback address literal.</summary>
    /// <param name="host">The host, as <see cref="Uri.IdnHost"/> gives it.</param>
    /// <returns><c>true</c> if it's a loopback host.</returns>
    internal static bool IsLoopbackHost(string host)
    {
        var normalized = NormalizeHost(host);
        return normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(normalized, out var address) && IsLoopback(address));
    }

    /// <summary>Gets a value indicating whether an address is a loopback address (127/8 or ::1, mapped or not).</summary>
    /// <param name="address">The address.</param>
    /// <returns><c>true</c> if it's loopback.</returns>
    internal static bool IsLoopback(IPAddress address) => IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    /// <summary>Normalizes a host for comparison: no IPv6 brackets, no trailing dot.</summary>
    /// <param name="host">The host.</param>
    /// <returns>The normalized host.</returns>
    internal static string NormalizeHost(string host)
    {
        var normalized = host.Trim();
        if (normalized.Length > 1 && normalized[0] == '[' && normalized[^1] == ']')
        {
            normalized = normalized[1..^1];
        }

        return normalized.TrimEnd('.');
    }

    private static bool IsPublicIPv4(byte[] b)
    {
        return b[0] switch
        {
            0 => false, // 0.0.0.0/8: "this network", unspecified.
            10 => false, // 10/8: private.
            100 when (b[1] & 0xC0) == 64 => false, // 100.64/10: carrier-grade NAT.
            127 => false, // 127/8: loopback.
            169 when b[1] == 254 => false, // 169.254/16: link-local.
            172 when (b[1] & 0xF0) == 16 => false, // 172.16/12: private.
            192 when b[1] == 0 && b[2] is 0 or 2 => false, // 192.0.0/24: IETF protocol assignments; 192.0.2/24: documentation.
            192 when b[1] == 88 && b[2] == 99 => false, // 192.88.99/24: deprecated 6to4 relay anycast.
            192 when b[1] == 168 => false, // 192.168/16: private.
            198 when (b[1] & 0xFE) == 18 => false, // 198.18/15: benchmarking.
            198 when b[1] == 51 && b[2] == 100 => false, // 198.51.100/24: documentation.
            203 when b[1] == 0 && b[2] == 113 => false, // 203.0.113/24: documentation.
            >= 224 => false, // 224/4 multicast, 240/4 reserved, 255.255.255.255 broadcast.
            _ => true,
        };
    }

    private static bool IsPublicIPv6(byte[] b)
    {
        // ::/96 holds :: (unspecified), ::1 (loopback) and the deprecated IPv4-compatible addresses.
        if (AllZero(b, 0, 12))
        {
            return false;
        }

        // 64:ff9b::/96 (NAT64) embeds an IPv4 address.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && AllZero(b, 4, 8))
        {
            return IsPublicIPv4([b[12], b[13], b[14], b[15]]);
        }

        // 2002::/16 (6to4) embeds an IPv4 address.
        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return IsPublicIPv4([b[2], b[3], b[4], b[5]]);
        }

        return !(
            (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b[4] == 0x00 && b[5] == 0x01) // 64:ff9b:1::/48: local-use NAT64.
            || (b[0] == 0x01 && b[1] == 0x00 && AllZero(b, 2, 6)) // 100::/64: discard-only.
            || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) // 2001:db8::/32: documentation.
            || (b[0] & 0xFE) == 0xFC // fc00::/7: unique-local.
            || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) // fe80::/10: link-local.
            || (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0) // fec0::/10: deprecated site-local.
            || b[0] == 0xFF); // ff00::/8: multicast.
    }

    private static bool AllZero(byte[] bytes, int start, int count)
    {
        for (var i = start; i < start + count; i++)
        {
            if (bytes[i] != 0)
            {
                return false;
            }
        }

        return true;
    }
}
