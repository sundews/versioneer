# Native AOT spike (Phase 0)

Checks that the libraries Versioneer plans to use work with Native AOT, both at publish time (no trim or AOT
warnings) and at run time.

```powershell
dotnet publish Source/Versioneer.Development.AotSpike -r win-x64 -c Release -o artifacts/publish/AotSpike
artifacts/publish/AotSpike/Versioneer.Development.AotSpike.exe --urls http://127.0.0.1:5072
# then open /spike, /challenge/github and /challenge/google
```

## Results, 2026-11-26 (.NET SDK 11.0.100, win-x64)

All three binaries published with **0 warnings**: `versioneer` (server) 9.7 MB, `vnr` 1.6 MB, `AotSpike` 18.6 MB.

| Library | Version | Publish | Run time |
|---|---|---|---|
| NuGet.Versioning | 8.0.0 | no warnings | Parses and orders versions, including revision, prerelease and metadata |
| Microsoft.IdentityModel.JsonWebTokens | 8.23.0 | no warnings | Creates an ES256 token, parses a JWKS, validates the token and reads its claims |
| YamlDotNet + static generator | 18.1.0 | no warnings | Parses `Versioneer.Server/protected-names.yaml` through the static context: 48 entries, 138 patterns |
| Npgsql (`NpgsqlSlimDataSourceBuilder`) | 11.0.0 | no warnings | Builds a data source and a command. **No database connection was made**; that is covered in Phase 1. |
| ASP.NET Core cookie + OAuth handler (GitHub) | 11.0.0 | no warnings | The challenge redirects to GitHub's authorize URL with a `state` parameter |
| Microsoft.AspNetCore.Authentication.OpenIdConnect (Google) | 11.0.0 | no warnings | Fetches Google's discovery document and redirects to its authorize URL with a `state` parameter |

Not checked yet:
- The full sign-in round trip (callback, token exchange, user info). That needs real client registrations (Phase 7).
- Linux builds and the container image (Phase 6).
- RazorSlices, OpenTelemetry and `Microsoft.AspNetCore.OpenApi` (added when first used).

Finding: **.NET 11 has no built-in Ed25519**, and Microsoft.IdentityModel doesn't support EdDSA. Deploy keys use
ECDSA P-256 / ES256 instead (plan §7.2).
