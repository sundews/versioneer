// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NetworkAddressesTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Development.Tests;

using System.Net;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Feeds.Http;

/// <summary>Which addresses the fetch guard connects to with private addresses refused (ADR 0016).</summary>
public sealed class NetworkAddressesTests
{
    [Test]
    [Arguments("8.8.8.8", true)]
    [Arguments("1.1.1.1", true)]
    [Arguments("140.82.112.3", true)]
    [Arguments("100.63.255.255", true)]
    [Arguments("100.128.0.0", true)]
    [Arguments("172.15.255.255", true)]
    [Arguments("172.32.0.0", true)]
    [Arguments("192.0.1.1", true)]
    [Arguments("192.169.0.1", true)]
    [Arguments("223.255.255.255", true)]
    [Arguments("0.0.0.0", false)]
    [Arguments("0.1.2.3", false)]
    [Arguments("10.0.0.1", false)]
    [Arguments("10.255.255.255", false)]
    [Arguments("100.64.0.1", false)]
    [Arguments("100.127.255.255", false)]
    [Arguments("127.0.0.1", false)]
    [Arguments("127.1.2.3", false)]
    [Arguments("169.254.169.254", false)]
    [Arguments("172.16.0.1", false)]
    [Arguments("172.31.255.255", false)]
    [Arguments("192.0.0.8", false)]
    [Arguments("192.0.2.1", false)]
    [Arguments("192.168.1.1", false)]
    [Arguments("198.18.0.1", false)]
    [Arguments("198.19.255.255", false)]
    [Arguments("198.51.100.7", false)]
    [Arguments("203.0.113.9", false)]
    [Arguments("224.0.0.1", false)]
    [Arguments("239.255.255.250", false)]
    [Arguments("240.0.0.1", false)]
    [Arguments("255.255.255.255", false)]
    public void IPv4_addresses_are_public_unless_reserved(string address, bool expected)
    {
        NetworkAddresses.IsPublic(IPAddress.Parse(address)).Should().Be(expected, address);
    }

    [Test]
    [Arguments("2606:4700:4700::1111", true)]
    [Arguments("2a00:1450:4001:82b::200e", true)]
    [Arguments("2001:4860:4860::8888", true)]
    [Arguments("::", false)]
    [Arguments("::1", false)]
    [Arguments("::7f00:1", false)]
    [Arguments("fe80::1", false)]
    [Arguments("febf:ffff::1", false)]
    [Arguments("fec0::1", false)]
    [Arguments("fc00::1", false)]
    [Arguments("fd12:3456:789a::1", false)]
    [Arguments("ff02::1", false)]
    [Arguments("ff05::1:3", false)]
    [Arguments("2001:db8::1", false)]
    [Arguments("100::1", false)]
    [Arguments("64:ff9b:1::1", false)]
    public void IPv6_addresses_are_public_unless_reserved(string address, bool expected)
    {
        NetworkAddresses.IsPublic(IPAddress.Parse(address)).Should().Be(expected, address);
    }

    [Test]
    [Arguments("::ffff:8.8.8.8", true)]
    [Arguments("::ffff:127.0.0.1", false)]
    [Arguments("::ffff:10.1.2.3", false)]
    [Arguments("::ffff:169.254.169.254", false)]
    [Arguments("::ffff:192.168.0.1", false)]
    [Arguments("64:ff9b::808:808", true)]
    [Arguments("64:ff9b::a00:1", false)]
    [Arguments("64:ff9b::7f00:1", false)]
    [Arguments("2002:808:808::1", true)]
    [Arguments("2002:c0a8:101::1", false)]
    [Arguments("2002:7f00:1::1", false)]
    public void IPv4_addresses_inside_IPv6_ones_are_checked_as_IPv4(string address, bool expected)
    {
        NetworkAddresses.IsPublic(IPAddress.Parse(address)).Should().Be(expected, address);
    }

    [Test]
    [Arguments("localhost", true)]
    [Arguments("LOCALHOST", true)]
    [Arguments("localhost.", true)]
    [Arguments("127.0.0.1", true)]
    [Arguments("127.9.8.7", true)]
    [Arguments("[::1]", true)]
    [Arguments("::1", true)]
    [Arguments("::ffff:127.0.0.1", true)]
    [Arguments("10.0.0.1", false)]
    [Arguments("example.com", false)]
    [Arguments("localhost.example.com", false)]
    public void Loopback_hosts_are_localhost_or_loopback_addresses(string host, bool expected)
    {
        NetworkAddresses.IsLoopbackHost(host).Should().Be(expected, host);
    }
}
