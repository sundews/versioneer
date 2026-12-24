# syntax=docker/dockerfile:1
# The Versioneer server (plan Phase 6). Native AOT can't cross-compile, so the image is built on the architecture it
# runs on (CI builds amd64 and arm64 on their own runners) and runs on runtime-deps chiseled: no shell, no package
# manager, a non-root user. Configuration comes from environment variables or secret files (Documentation/self-hosting.md).
ARG DOTNET_VERSION=11.0

# .NET 11's images are based on Ubuntu 26.04 (resolute); the -aot SDK image has the native toolchain Native AOT needs.
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION}-resolute-aot AS build
WORKDIR /src
ARG TARGETARCH

# Restore first, so the packages stay cached while only sources change.
COPY Source/global.json Source/NuGet.config Source/Directory.Build.props Source/Directory.Build.targets Source/Directory.Packages.props Source/.editorconfig Source/
COPY Source/Build/ Source/Build/
COPY Source/Versioneer.Domain/Versioneer.Domain.csproj Source/Versioneer.Domain/
COPY Source/Versioneer.Infrastructure/Versioneer.Infrastructure.csproj Source/Versioneer.Infrastructure/
COPY Source/Versioneer.Server/Versioneer.Server.csproj Source/Versioneer.Server/
RUN rid=linux-$([ "$TARGETARCH" = "arm64" ] && echo arm64 || echo x64) \
    && dotnet restore Source/Versioneer.Server -r $rid

COPY Source/Versioneer.Domain/ Source/Versioneer.Domain/
COPY Source/Versioneer.Infrastructure/ Source/Versioneer.Infrastructure/
COPY Source/Versioneer.Server/ Source/Versioneer.Server/
ARG COMMIT_ID=
ARG BUILD_VERSION=
RUN rid=linux-$([ "$TARGETARCH" = "arm64" ] && echo arm64 || echo x64) \
    && dotnet publish Source/Versioneer.Server -c Release -r $rid --no-restore -o /app -p:CommitId=$COMMIT_ID -p:BuildVersion=$BUILD_VERSION \
    && rm -f /app/*.dbg /app/*.pdb

# -extra has ICU, which the SQL Server driver needs also when nothing is translated.
FROM mcr.microsoft.com/dotnet/runtime-deps:${DOTNET_VERSION}-resolute-chiseled-extra
LABEL org.opencontainers.image.title="Versioneer" \
      org.opencontainers.image.description="A version authority for package builds." \
      org.opencontainers.image.source="https://github.com/sundews/versioneer" \
      org.opencontainers.image.licenses="MIT"
WORKDIR /app
COPY --from=build /app/ ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
# The chiseled image's non-root user (app, UID 1654).
USER $APP_UID
# No shell or curl in the image: the server binary checks /health/ready itself.
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --retries=3 CMD ["/app/versioneer", "--health-check"]
ENTRYPOINT ["/app/versioneer"]
