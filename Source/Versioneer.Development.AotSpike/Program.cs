// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Program.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.AotSpike;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using NuGet.Versioning;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

public static class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, SpikeJsonContext.Default));
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie()
            .AddOAuth("github", o =>
            {
                o.ClientId = "spike";
                o.ClientSecret = "spike";
                o.AuthorizationEndpoint = "https://github.com/login/oauth/authorize";
                o.TokenEndpoint = "https://github.com/login/oauth/access_token";
                o.UserInformationEndpoint = "https://api.github.com/user";
                o.CallbackPath = "/signin-github";
            })
            .AddOpenIdConnect("google", o =>
            {
                o.Authority = "https://accounts.google.com";
                o.ClientId = "spike";
                o.ClientSecret = "spike";
                o.ResponseType = "code";
                o.CallbackPath = "/signin-google";
            });

        var app = builder.Build();
        app.MapGet("/spike", RunChecksAsync);
        app.MapGet("/challenge/{scheme}", (string scheme) => Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [scheme]));
        app.Run();
    }

    private static async Task<List<CheckResult>> RunChecksAsync()
    {
        var results = new List<CheckResult>();
        await Check(results, "NuGet.Versioning", () =>
        {
            var versions = new[] { "1.2.10", "1.2.9", "1.2.10-u20261126-102030-dev", "1.2.3.4+abc" }.Select(NuGetVersion.Parse).OrderByDescending(x => x).ToList();
            return Task.FromResult(string.Join(" > ", versions.Select(x => x.ToFullString())));
        });

        await Check(results, "Microsoft.IdentityModel.JsonWebTokens (ES256 create, JWKS parse, validate)", async () =>
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var key = new ECDsaSecurityKey(ecdsa) { KeyId = "k1" };
            var handler = new JsonWebTokenHandler();
            var token = handler.CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "https://issuer.spike",
                Audience = "versioneer",
                Expires = DateTime.UtcNow.AddMinutes(5),
                Claims = new Dictionary<string, object> { ["repository_id"] = "123", ["run_id"] = 42 },
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256),
            });
            var parameters = ecdsa.ExportParameters(false);
            var jwks = $$"""{"keys":[{"kty":"EC","crv":"P-256","kid":"k1","use":"sig","x":"{{Base64UrlEncoder.Encode(parameters.Q.X!)}}","y":"{{Base64UrlEncoder.Encode(parameters.Q.Y!)}}"}]}""";
            var keySet = new JsonWebKeySet(jwks);
            var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidIssuer = "https://issuer.spike",
                ValidAudience = "versioneer",
                IssuerSigningKeys = keySet.GetSigningKeys(),
            });
            if (!result.IsValid)
            {
                throw result.Exception ?? new InvalidOperationException("Token not valid");
            }

            return $"valid, repository_id={result.Claims["repository_id"]}, run_id={result.Claims["run_id"]}";
        });

        await Check(results, "YamlDotNet static context (protected-names.yaml)", () =>
        {
            var deserializer = new StaticDeserializerBuilder(new SpikeYamlContext())
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .Build();
            var file = deserializer.Deserialize<ProtectedNamesFile>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "protected-names.yaml")));
            var patterns = file.Entries.Sum(x => x.Patterns.Values.Sum(p => p.Count));
            var microsoft = file.Entries.First(x => x.Name == "Microsoft");
            return Task.FromResult($"version {file.Version}, {file.Entries.Count} entries, {patterns} patterns, Microsoft nuget: {string.Join(" ", microsoft.Patterns["nuget"])}");
        });

        await Check(results, "Npgsql slim data source (no connection)", async () =>
        {
            await using var dataSource = new NpgsqlSlimDataSourceBuilder("Host=localhost;Database=versioneer;Username=spike").Build();
            await using var command = dataSource.CreateCommand("select 1");
            command.Parameters.Add(new NpgsqlParameter<string>("p", "x"));
            return $"built, command: {command.CommandText}";
        });

        return results;
    }

    private static async Task Check(List<CheckResult> results, string name, Func<Task<string>> check)
    {
        try
        {
            results.Add(new CheckResult(name, true, await check()));
        }
        catch (Exception exception)
        {
            results.Add(new CheckResult(name, false, $"{exception.GetType().Name}: {exception.Message}"));
        }
    }
}

public sealed record CheckResult(string Name, bool Ok, string Detail);

public sealed class ProtectedNamesFile
{
    public int Version { get; set; }

    public List<ProtectedNameEntry> Entries { get; set; } = [];
}

public sealed class ProtectedNameEntry
{
    public string Name { get; set; } = string.Empty;

    public List<string> Domains { get; set; } = [];

    public Dictionary<string, List<string>> Patterns { get; set; } = [];
}

[YamlStaticContext]
[YamlSerializable(typeof(ProtectedNamesFile))]
[YamlSerializable(typeof(ProtectedNameEntry))]
public partial class SpikeYamlContext : StaticContext
{
}

[JsonSerializable(typeof(List<CheckResult>))]
internal sealed partial class SpikeJsonContext : JsonSerializerContext
{
}
