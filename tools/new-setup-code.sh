#!/usr/bin/env bash
# Run once by the developer on the Mac: bash tools/new-setup-code.sh
# Makes the one-time setup code, which sets the first team password (task T-002).
# The code stays in .local/setup-code.txt, which git ignores. Only its SHA-256 goes into
# hosting/web.config, which is public. The code is never printed.
set -euo pipefail
umask 077
root="$(cd "$(dirname "$0")/.." && pwd)"
code="$root/.local/setup-code.txt"
config="$root/hosting/web.config"

if ! grep -q 'name="LTX_SETUP_HASH" value=""' "$config"; then
  echo "hosting/web.config already has a hash. Nothing was changed."
  exit 0
fi
mkdir -p "$root/.local"
if [ ! -s "$code" ]; then openssl rand -hex 32 > "$code"; fi # 256 random bits
if ! grep -Eqx '[0-9a-f]{64}' "$code"; then
  echo ".local/setup-code.txt does not hold a code made by this script." >&2
  exit 1
fi
hash="$(tr -d '\r\n' < "$code" | shasum -a 256 | cut -d ' ' -f 1)"
new="$(mktemp)"
sed "s/name=\"LTX_SETUP_HASH\" value=\"\"/name=\"LTX_SETUP_HASH\" value=\"$hash\"/" "$config" > "$new"
cat "$new" > "$config"
rm -f "$new"
grep -q "$hash" "$config"
echo "Done. Commit hosting/web.config. The code is in .local/setup-code.txt: never commit or share it."
