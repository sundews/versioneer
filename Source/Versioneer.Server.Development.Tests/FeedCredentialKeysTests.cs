// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialKeysTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using TUnit.Core;
using Versioneer.Domain.Management;
using Versioneer.Server.Api;
using Versioneer.Server.Feeds;

/// <summary>
/// Feed credential encryption (ADR 0018): AES-256-GCM with the prefix as associated data, key IDs, key changes, the
/// key settings, and the checks of a credential to store. No database or network.
/// </summary>
public sealed class FeedCredentialKeysTests
{
    private const string Prefix = "https://pkgs.example.com/acme/";
    private const string Secret = "s3cret-token-value";

    [Test]
    public void Secret_round_trips_with_a_fresh_nonce_each_time()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var keys = new FeedCredentialKeys(key);

        var (first, keyId) = keys.Encrypt(Prefix, Secret);
        var (second, _) = keys.Encrypt(Prefix, Secret);
        var decrypted = keys.TryDecrypt(Prefix, first, keyId, out var secret, out var error);

        decrypted.Should().BeTrue(error);
        secret.Should().Be(Secret);
        first.Length.Should().Be(12 + Encoding.UTF8.GetByteCount(Secret) + 16, "nonce, ciphertext and tag");
        first.Should().NotEqual(second, "each secret gets its own random nonce");
        Contains(first, Encoding.UTF8.GetBytes(Secret)).Should().BeFalse();
        keyId.Should().Be(Convert.ToHexStringLower(SHA256.HashData(key)[..8])).And.MatchRegex("^[0-9a-f]{16}$");
        keys.CurrentKeyId.Should().Be(keyId);
        keys.IsEnabled.Should().BeTrue();
        FeedCredentialKeys.Disabled.IsEnabled.Should().BeFalse();
    }

    [Test]
    public void Tampered_secret_or_another_prefix_does_not_decrypt()
    {
        var keys = new FeedCredentialKeys(RandomNumberGenerator.GetBytes(32));
        var (sealedSecret, keyId) = keys.Encrypt(Prefix, Secret);
        var tampered = sealedSecret.ToArray();
        tampered[14] ^= 1;
        var tamperedTag = sealedSecret.ToArray();
        tamperedTag[^1] ^= 1;

        var changed = keys.TryDecrypt(Prefix, tampered, keyId, out var changedSecret, out var changedError);
        var changedTag = keys.TryDecrypt(Prefix, tamperedTag, keyId, out _, out _);
        var moved = keys.TryDecrypt("https://pkgs.example.com/other/", sealedSecret, keyId, out var movedSecret, out var movedError);
        var truncated = keys.TryDecrypt(Prefix, sealedSecret.AsSpan(0, 20), keyId, out _, out var truncatedError);

        changed.Should().BeFalse();
        changedTag.Should().BeFalse();
        moved.Should().BeFalse("the prefix is the associated data: a secret can't be moved to another prefix");
        truncated.Should().BeFalse();
        changedSecret.Should().BeEmpty();
        movedSecret.Should().BeEmpty();
        changedError.Should().Contain(keyId).And.NotContain(Secret);
        movedError.Should().Contain("another prefix").And.NotContain(Secret);
        truncatedError.Should().Contain("too short");
    }

    [Test]
    public void Previous_key_still_decrypts_and_new_secrets_use_the_current_key()
    {
        var oldKey = RandomNumberGenerator.GetBytes(32);
        var newKey = RandomNumberGenerator.GetBytes(32);
        var before = new FeedCredentialKeys(oldKey);
        var (oldSecret, oldKeyId) = before.Encrypt(Prefix, Secret);
        var during = new FeedCredentialKeys(newKey, [oldKey]);
        var after = new FeedCredentialKeys(newKey);

        var (newSecret, newKeyId) = during.Encrypt(Prefix, "new-" + Secret);
        var oldDuring = during.TryDecrypt(Prefix, oldSecret, oldKeyId, out var oldDecrypted, out _);
        var newDuring = during.TryDecrypt(Prefix, newSecret, newKeyId, out var newDecrypted, out _);
        var oldAfter = after.TryDecrypt(Prefix, oldSecret, oldKeyId, out _, out var oldAfterError);

        newKeyId.Should().Be(FeedCredentialKeys.IdOf(newKey)).And.NotBe(oldKeyId);
        oldDuring.Should().BeTrue();
        oldDecrypted.Should().Be(Secret);
        newDuring.Should().BeTrue();
        newDecrypted.Should().Be("new-" + Secret);
        oldAfter.Should().BeFalse("the old key is gone");
        oldAfterError.Should().Contain(oldKeyId).And.Contain("isn't configured");
    }

    [Test]
    public void Keys_are_read_as_base64_or_from_a_file_and_bad_ones_name_the_setting()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var previous = RandomNumberGenerator.GetBytes(32);
        var base64File = Path.Combine(Path.GetTempPath(), $"versioneer-key-{Guid.NewGuid():N}.txt");
        var rawFile = Path.Combine(Path.GetTempPath(), $"versioneer-key-{Guid.NewGuid():N}.bin");
        File.WriteAllText(base64File, Convert.ToBase64String(key) + "\n");
        File.WriteAllBytes(rawFile, previous);
        try
        {
            var none = FeedCredentialKeys.From(Configuration());
            var inline = FeedCredentialKeys.From(Configuration(("CredentialKey", Convert.ToBase64String(key))));
            var fromFiles = FeedCredentialKeys.From(Configuration(("CredentialKey", base64File), ("PreviousCredentialKeys:0", rawFile)));
            var tooShort = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var shortKey = () => FeedCredentialKeys.From(Configuration(("CredentialKey", tooShort)));
            var missingFile = () => FeedCredentialKeys.From(Configuration(("CredentialKey", Path.Combine(Path.GetTempPath(), "no-such-versioneer-key"))));
            var badPrevious = () => FeedCredentialKeys.From(Configuration(("CredentialKey", Convert.ToBase64String(key)), ("PreviousCredentialKeys:0", tooShort)));
            var previousOnly = () => FeedCredentialKeys.From(Configuration(("PreviousCredentialKeys:0", Convert.ToBase64String(previous))));
            var (sealedByPrevious, previousId) = new FeedCredentialKeys(previous).Encrypt(Prefix, Secret);

            none.Should().BeSameAs(FeedCredentialKeys.Disabled);
            inline.CurrentKeyId.Should().Be(FeedCredentialKeys.IdOf(key));
            fromFiles.CurrentKeyId.Should().Be(FeedCredentialKeys.IdOf(key));
            fromFiles.TryDecrypt(Prefix, sealedByPrevious, previousId, out var secret, out _).Should().BeTrue();
            secret.Should().Be(Secret);
            shortKey.Should().Throw<InvalidOperationException>().WithMessage("Versioneer:Feeds:CredentialKey must be 32 random bytes*")
                .Which.Message.Should().NotContain(tooShort);
            missingFile.Should().Throw<InvalidOperationException>().WithMessage("Versioneer:Feeds:CredentialKey*");
            badPrevious.Should().Throw<InvalidOperationException>().WithMessage("Versioneer:Feeds:PreviousCredentialKeys:0 must be*")
                .Which.Message.Should().NotContain(tooShort);
            previousOnly.Should().Throw<InvalidOperationException>().WithMessage("*Versioneer:Feeds:CredentialKey*");
        }
        finally
        {
            File.Delete(base64File);
            File.Delete(rawFile);
        }
    }

    [Test]
    public void Prefix_is_made_canonical_and_must_be_one_the_server_may_fetch()
    {
        using var fetcher = Fetcher("pkgs.example.com", "*.internal.example");

        var canonical = FeedCredentialEndpoints.CanonicalPrefix(" HTTPS://Pkgs.Example.COM:443/acme/_packaging/feed ", fetcher);
        var root = FeedCredentialEndpoints.CanonicalPrefix("https://registry.internal.example", fetcher);
        var errors = new Dictionary<string, string?>
        {
            ["https://user:hunter2@pkgs.example.com/acme/"] = "user name or password",
            ["https://pkgs.example.com/acme/?api-version=1"] = "query or a fragment",
            ["https://pkgs.example.com/acme/#top"] = "query or a fragment",
            ["ftp://pkgs.example.com/acme/"] = "absolute http(s) URL",
            ["/acme/"] = "absolute http(s) URL",
            ["https://nuget.example.org/acme/"] = "isn't on the allow-list",
            ["http://pkgs.example.com/acme/"] = "only https",
            [string.Empty] = "is required",
        }.ToDictionary(x => x.Key, x => Error(() => FeedCredentialEndpoints.CanonicalPrefix(x.Key, fetcher)));

        canonical.Should().Be("https://pkgs.example.com/acme/_packaging/feed/");
        root.Should().Be("https://registry.internal.example/");
        errors["https://user:hunter2@pkgs.example.com/acme/"].Should().Contain("user name or password").And.NotContain("hunter2");
        errors["https://pkgs.example.com/acme/?api-version=1"].Should().Contain("query or a fragment");
        errors["https://pkgs.example.com/acme/#top"].Should().Contain("query or a fragment");
        errors["ftp://pkgs.example.com/acme/"].Should().Contain("absolute http(s) URL");
        errors["/acme/"].Should().Contain("absolute http(s) URL");
        errors["https://nuget.example.org/acme/"].Should().Contain("isn't on the allow-list");
        errors["http://pkgs.example.com/acme/"].Should().Contain("only https");
        errors[string.Empty].Should().Contain("is required");
    }

    [Test]
    public void Credential_is_checked_for_its_scheme_user_name_and_secret()
    {
        using var fetcher = Fetcher("pkgs.example.com");

        var basic = FeedCredentialEndpoints.Check(new FeedCredentialBody(Prefix, "Basic", "ci", Secret), fetcher);
        var bearer = FeedCredentialEndpoints.Check(new FeedCredentialBody(Prefix, "bearer", null, Secret), fetcher);
        var errors = new[]
        {
            Error(() => FeedCredentialEndpoints.Check(new FeedCredentialBody(Prefix, "digest", null, Secret), fetcher)),
            Error(() => FeedCredentialEndpoints.Check(new FeedCredentialBody(Prefix, "basic", null, Secret), fetcher)),
            Error(() => FeedCredentialEndpoints.Check(new FeedCredentialBody(Prefix, "basic", "a:b", Secret), fetcher)),
            Error(() => FeedCredentialEndpoints.Check(new FeedCredentialBody(Prefix, "bearer", "ci", Secret), fetcher)),
            Error(() => FeedCredentialEndpoints.Check(new FeedCredentialBody(Prefix, "token", null, null), fetcher)),
            Error(() => FeedCredentialEndpoints.Check(new FeedCredentialBody(Prefix, "token", null, Secret + "\r\nX-Evil: 1"), fetcher)),
            Error(() => FeedCredentialEndpoints.Check(new FeedCredentialBody(Prefix, "token", null, "Bearer " + Secret), fetcher)),
        };

        basic.Scheme.Should().Be("basic");
        basic.Header().ToString().Should().Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("ci:" + Secret)));
        bearer.Header().ToString().Should().Be("Bearer " + Secret);
        bearer.Username.Should().BeNull();
        errors[0].Should().Contain("'scheme' must be one of basic, bearer, token");
        errors[1].Should().Contain("needs a 'username'");
        errors[2].Should().Contain("no ':'");
        errors[3].Should().Contain("Only a basic credential has a 'username'");
        errors[4].Should().Contain("'secret' is required");
        errors[5].Should().Contain("control character");
        errors[6].Should().Contain("can't have a space");
        errors.Should().AllSatisfy(x => x.Should().NotContain(Secret));
    }

    private static FeedFetcher Fetcher(params string[] hosts)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(hosts.Select((x, i) => new KeyValuePair<string, string?>($"{FeedSettings.Section}:AllowedHosts:{i}", x)))
            .Build();
        return new FeedFetcher(FeedSettings.From(configuration), null);
    }

    private static string? Error(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (ManagementException exception)
        {
            exception.Error.Should().Be(ManagementError.InvalidRequest);
            return exception.Message;
        }
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(x => new KeyValuePair<string, string?>($"{FeedSettings.Section}:{x.Key}", x.Value)))
            .Build();

    private static bool Contains(byte[] haystack, byte[] needle) =>
        Enumerable.Range(0, haystack.Length - needle.Length + 1).Any(i => haystack.AsSpan(i, needle.Length).SequenceEqual(needle));
}
