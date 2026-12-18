#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
OUT="$ROOT/artifacts/verify/trusted-artifact"
PLUGIN="$OUT/plugin"

cd "$ROOT"
rm -rf "$OUT"
mkdir -p "$PLUGIN"

echo "[1/4] publish trusted legacy plugin"
dotnet publish "$ROOT/legacy/src/WhiteBoard.Plugin/WhiteBoard.Plugin.csproj" \
  -c Release -o "$PLUGIN" --nologo -v q

echo "[2/4] verify publish layout"
for fileName in \
  WhiteBoard.Plugin.dll \
  WhiteBoard.Plugin.deps.json \
  WhiteBoard.Core.dll \
  WhiteBoard.UI.dll \
  WhiteBoard.Protocol.dll \
  WhiteBoard.Contracts.dll \
  WhiteBoard.Contracts.Wpf.dll \
  RBush.dll \
  System.IO.Hashing.dll \
  Microsoft.AspNetCore.SignalR.Client.dll; do
  if [ ! -f "$PLUGIN/$fileName" ]; then
    echo "trusted-artifact-failed: missing $fileName" >&2
    exit 1
  fi
done

echo "[3/4] restore and build package-only Spike tests"
dotnet restore "$ROOT/tests/StellarDraw.Axinyp.Spike.Tests/StellarDraw.Axinyp.Spike.Tests.csproj" \
  --configfile "$ROOT/consumers/StellarDraw.Axinyp.Spike/NuGet.Config" --nologo -v q
dotnet build "$ROOT/tests/StellarDraw.Axinyp.Spike.Tests/StellarDraw.Axinyp.Spike.Tests.csproj" \
  -c Release --no-restore --nologo -v q

echo "[4/4] run LegacyCompatibility smoke against published package"
STELLARDRAW_TRUSTED_LEGACY_PLUGIN="$PLUGIN/WhiteBoard.Plugin.dll" \
STELLARDRAW_TRUSTED_LEGACY_REQUIRED=1 \
  dotnet test "$ROOT/tests/StellarDraw.Axinyp.Spike.Tests/StellarDraw.Axinyp.Spike.Tests.csproj" \
  -c Release --no-build --nologo --filter "Category=LegacyCompatibility" \
  --logger "trx;LogFileName=trusted.trx" \
  --results-directory "$OUT/results"

node - "$OUT/results" <<'JS'
const fs = require('node:fs');
const path = require('node:path');
const dir = process.argv[2];
const trx = fs.readdirSync(dir).find((file) => file.endsWith('.trx'));
if (!trx) {
  console.error('trusted-artifact-failed: 未生成 TRX，smoke 可能未执行');
  process.exit(1);
}
const xml = fs.readFileSync(path.join(dir, trx), 'utf8');
const results = xml.match(/<UnitTestResult\b[^>]*>/g) ?? [];
const target = results.filter((tag) => /testName="[^"]*AttachesAndDetachesView[^"]*"/.test(tag));
if (target.length === 0) {
  console.error('trusted-artifact-failed: TRX 中没有目标 smoke 用例，过滤条件可能已失效');
  process.exit(1);
}
if (!target.every((tag) => /outcome="Passed"/.test(tag))) {
  console.error('trusted-artifact-failed: 目标 smoke 未通过');
  process.exit(1);
}
console.log(`trusted-artifact-ok: ${target.length} 个目标用例实际执行并通过`);
JS
