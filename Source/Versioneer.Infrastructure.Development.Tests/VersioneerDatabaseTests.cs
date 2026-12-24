// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioneerDatabaseTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Npgsql;
using TUnit.Core;

/// <summary>PostgreSQL connections against a listener that only answers PostgreSQL's TLS question.</summary>
public sealed class VersioneerDatabaseTests
{
    private const int SslRequest = 80877103;
    private const byte TlsHandshake = 0x16;

    [Test]
    public async Task A_connection_string_that_requires_TLS_starts_a_TLS_handshake()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var database = VersioneerDatabase.Create(DatabaseProvider.Postgres, $"Host=127.0.0.1;Port={port};Username=u;Password=p;SSL Mode=Require;Timeout=20");
        var first = AnswerAsync(listener, timeout.Token);

        var open = async () => await database.DataSource.OpenConnectionAsync(timeout.Token);

        await open.Should().ThrowAsync<NpgsqlException>("the listener hangs up after the client's first TLS byte");
        (await first).Should().Be(TlsHandshake);
    }

    private static async Task<byte> AnswerAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            var stream = client.GetStream();
            var request = new byte[8]; // the length 8 and a code
            if (await stream.ReadAtLeastAsync(request, request.Length, false, cancellationToken) < request.Length)
            {
                continue; // Npgsql may open a connection for GSSAPI first and give it up
            }

            BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4)).Should().Be(SslRequest);
            await stream.WriteAsync(new[] { (byte)'S' }, cancellationToken);
            var handshake = new byte[1];
            await stream.ReadExactlyAsync(handshake, cancellationToken);
            return handshake[0];
        }
    }
}
