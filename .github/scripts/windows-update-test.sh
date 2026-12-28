#!/usr/bin/env bash
# Builds two FreeFlow versions with a throwaway key and lets the end-to-end driver update one to the
# other from a local server. Run from the repository root on Windows, after building out/e2e.
# Usage: windows-update-test.sh <artifacts directory>
set -euo pipefail

WINDOWS_UPDATE_SIGNING_KEY="$(openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256)"
export WINDOWS_UPDATE_SIGNING_KEY
PUBLIC_KEY="$(printf '%s\n' "$WINDOWS_UPDATE_SIGNING_KEY" | openssl pkey -pubout -outform DER | base64 -w0)"
for VERSION in 0.1.900 0.1.901; do
  dotnet publish windows/src/FreeFlow.Windows -c Release -r win-x64 \
    "-p:Version=$VERSION" "-p:UpdatePublicKey=$PUBLIC_KEY" -o "out/update-$VERSION"
done

mkdir -p out/releases/0.1.901 out/releases/0.1.902-broken
cp out/update-0.1.901/FreeFlow.exe out/releases/0.1.901/FreeFlow-windows-x64.exe
cp /c/Windows/System32/hostname.exe out/releases/0.1.902-broken/FreeFlow-windows-x64.exe
.github/scripts/windows-update-manifest.sh 0.1.901 out/releases/0.1.901
.github/scripts/windows-update-manifest.sh 0.1.902 out/releases/0.1.902-broken

out/e2e/FreeFlow.E2E.exe update out/update-0.1.900/FreeFlow.exe out/releases "$1"
