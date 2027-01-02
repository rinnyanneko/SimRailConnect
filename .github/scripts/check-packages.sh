#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright (c) 2026 rinnyanneko
#
# check-packages.sh <directory>: installs the two packages from the directory as a user would, starts srmqtt and
# uses the library in a new project. Finds what the unit tests cannot see: a package without its dependency or profiles.
set -euo pipefail

native() { if command -v cygpath > /dev/null; then cygpath -m "$1"; else echo "$1"; fi; }

repo=$(cd "$(dirname "$0")/../.." && pwd)
packages=$(native "$(cd "$1" && pwd)")
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

shopt -s nullglob
found=("$1"/SimRailConnect.Mqtt.Cli.*.nupkg)
[ ${#found[@]} -eq 1 ] || { echo "expected one SimRailConnect.Mqtt.Cli package in $1, found ${#found[@]}" >&2; exit 1; }
version=$(basename "${found[0]}" .nupkg)
version=${version#SimRailConnect.Mqtt.Cli.}
profiles=("$repo"/src/SimRailConnect.Mqtt/Profiles/Data/*.json)
vehicles=$((${#profiles[@]} - 1)) # without general.json
echo "version $version, $vehicles vehicle profiles"

# A cache of its own: a package of the same version from an earlier run must not be used instead.
NUGET_PACKAGES=$(native "$work/cache")
export NUGET_PACKAGES DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

mkdir "$work/app"
cd "$work/app"
cat > nuget.config << EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="local" value="$packages" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="SimRailConnect.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF

echo "--- srmqtt"
dotnet tool install SimRailConnect.Mqtt.Cli --version "$version" --tool-path tools --configfile nuget.config
tools/srmqtt --help

echo "--- library"
cat > app.csproj << EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SimRailConnect.Mqtt" Version="[$version]" />
  </ItemGroup>
</Project>
EOF
cat > Program.cs << 'EOF'
using System;
using SimRailConnect.Mqtt;
using SimRailConnect.Mqtt.Profiles;

await using var client = new SimRailMqttClient(new SimRailMqttOptions { ClientId = "package-check" });
var vehicles = ProfileLoader.LoadVehicles(null).Count;
Console.WriteLine($"{client.Current.Connection}, {vehicles} vehicle profiles");
return vehicles == int.Parse(args[0]) ? 0 : 1;
EOF
dotnet run -- "$vehicles"
echo "packages are usable"
