#!/usr/bin/env bash
# Writes and signs the update description that the Windows app verifies before installing.
# Usage: windows-update-manifest.sh <version> <directory with the FreeFlow-windows-*.exe files>
# The ECDSA P-256 private key (PEM) is read from WINDOWS_UPDATE_SIGNING_KEY.
set -euo pipefail

VERSION="$1"
DIR="$2"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "invalid version: $VERSION" >&2; exit 1; }
: "${WINDOWS_UPDATE_SIGNING_KEY:?WINDOWS_UPDATE_SIGNING_KEY is not set}"

cd "$DIR"
FILES="[]"
for FILE in FreeFlow-windows-*.exe; do
  FILES="$(jq -c --arg name "$FILE" --argjson size "$(wc -c < "$FILE")" --arg sha "$(sha256sum "$FILE" | cut -d' ' -f1)" \
    '. + [{name: $name, size: $size, sha256: $sha}]' <<< "$FILES")"
done
jq -n --arg version "$VERSION" --argjson files "$FILES" '{version: $version, files: $files}' > windows-update.json

umask 077
KEYS="$(mktemp -d)"
trap 'rm -rf "$KEYS"' EXIT
printf '%s\n' "$WINDOWS_UPDATE_SIGNING_KEY" | tr -d '\r' > "$KEYS/private.pem"
openssl pkey -in "$KEYS/private.pem" -pubout -out "$KEYS/public.pem"
openssl dgst -sha256 -sign "$KEYS/private.pem" -out windows-update.json.sig windows-update.json
openssl dgst -sha256 -verify "$KEYS/public.pem" -signature windows-update.json.sig windows-update.json
sha256sum FreeFlow-windows-*.exe windows-update.json > SHA256SUMS
