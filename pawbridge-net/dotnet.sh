#!/bin/sh
# Runs the .NET SDK kept in build/dotnet (installed on first use), with NuGet's
# package cache and the SDK's own files under build/ too, so nothing lands in ~.
#   ./dotnet.sh build, ./dotnet.sh run --project src/PawBridge, ...
set -eu
# CI (and anyone with a .NET 10 SDK installed) can use theirs instead.
[ -n "${PAWBRIDGE_SYSTEM_DOTNET:-}" ] && exec dotnet "$@"
HERE=$(cd "$(dirname "$0")" && pwd)
SDK=$HERE/build/dotnet
if [ ! -x "$SDK/dotnet" ]; then
    mkdir -p "$HERE/build"
    curl -fsSL -o "$HERE/build/dotnet-install.sh" https://dot.net/v1/dotnet-install.sh
    bash "$HERE/build/dotnet-install.sh" --channel 10.0 --install-dir "$SDK" --no-path
fi
export DOTNET_ROOT="$SDK" DOTNET_CLI_HOME="$HERE/build" NUGET_PACKAGES="$HERE/build/nuget"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
exec "$SDK/dotnet" "$@"
