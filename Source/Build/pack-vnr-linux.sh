#!/usr/bin/env bash
# Packs vnr for one Linux RID in the container the .NET runtime itself is built in. Its root file systems are old ones,
# so the program also starts on older distributions than the CI runner's, and on Alpine. The containers run on x64 and
# build for x64 and Arm64. The .NET SDK is the machine's own.
#
#   Source/Build/pack-vnr-linux.sh <rid> <output folder> [dotnet pack arguments]
set -euo pipefail

rid=$1
output=$2
shift 2

case "$rid" in
  linux-x64) image=cross-amd64 root=x64 ;;
  linux-arm64) image=cross-arm64 root=arm64 ;;
  linux-musl-x64) image=cross-amd64-musl root=x64 ;;
  linux-musl-arm64) image=cross-arm64-musl root=arm64 ;;
  *) echo "Unknown RID: $rid" >&2; exit 1 ;;
esac

repository=$(cd "$(dirname "$0")/../.." && pwd)
dotnet=$(dirname "$(readlink -f "$(command -v dotnet)")")
packages=${NUGET_PACKAGES:-$HOME/.nuget/packages}
mkdir -p "$packages" "$output"
output=$(cd "$output" && pwd)

# As the user who runs this, so the files stay theirs.
docker run --rm --user "$(id -u):$(id -g)" \
  --volume "$repository:$repository" --workdir "$repository" \
  --volume "$output:$output" \
  --volume "$dotnet:/usr/share/dotnet:ro" \
  --volume "$packages:/nuget" --env NUGET_PACKAGES=/nuget \
  --env HOME=/tmp --env DOTNET_CLI_HOME=/tmp --env DOTNET_NOLOGO=1 --env DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  --env DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 --env BuildVersion \
  "mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-net11.0-$image" \
  /usr/share/dotnet/dotnet pack Source/Versioneer.Cli -r "$rid" -c Release -o "$output" \
  -p:SysRoot="/crossrootfs/$root" -p:LinkerFlavor=lld "$@"
