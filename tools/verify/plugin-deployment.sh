#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
OUT="$ROOT/artifacts/verify/plugin-deployment"
PLUGIN="$OUT/plugin"
PROBE="$ROOT/tests/Axinyp.AppFramework.PluginDeploymentProbe/bin/Release/net11.0/Axinyp.AppFramework.PluginDeploymentProbe.dll"

cd "$ROOT"
rm -rf "$OUT"
mkdir -p "$PLUGIN"

echo "[1/3] publish fixture plugin"
dotnet publish "$ROOT/tests/fixtures/PluginDeployment/PluginDeployment.csproj" \
  -c Release -o "$PLUGIN" --nologo -v q

echo "[2/3] build deployment probe"
dotnet build "$ROOT/tests/Axinyp.AppFramework.PluginDeploymentProbe/Axinyp.AppFramework.PluginDeploymentProbe.csproj" \
  -c Release --nologo -v q

echo "[3/3] run deployment probe"
dotnet exec "$PROBE" "$PLUGIN" "$OUT/probe.txt"
