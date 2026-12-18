#!/usr/bin/env bash
# Encrypt/decrypt the private ECU key files used by BmwCoder.DmeFlasher.Tests.
# Only the .gpg files are committed; the passphrase lives in the KEYS_PASSPHRASE
# GitHub secret and, locally, in the KEYS_PASSPHRASE env var or KEYS_PASSPHRASE_FILE.
#
#   scripts/test-keys.sh decrypt   # *.xml.gpg -> *.xml (used by CI and local setup)
#   scripts/test-keys.sh encrypt   # *.xml -> *.xml.gpg (after the XMLs change)
set -euo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/tests/BmwCoder.DmeFlasher.Tests"
files=(authentication-keys ncod-sig-keys)

pass_args=()
if [[ -n "${KEYS_PASSPHRASE:-}" ]]; then
  pass_file="$(mktemp)"; trap 'rm -f "$pass_file"' EXIT
  printf '%s' "$KEYS_PASSPHRASE" > "$pass_file"
  pass_args=(--passphrase-file "$pass_file")
elif [[ -n "${KEYS_PASSPHRASE_FILE:-}" ]]; then
  pass_args=(--passphrase-file "$KEYS_PASSPHRASE_FILE")
else
  echo "Set KEYS_PASSPHRASE or KEYS_PASSPHRASE_FILE." >&2; exit 1
fi

case "${1:-}" in
  decrypt)
    for f in "${files[@]}"; do
      gpg --batch --yes --quiet --pinentry-mode loopback "${pass_args[@]}" \
          -o "$dir/$f.xml" -d "$dir/$f.xml.gpg"
      echo "decrypted $f.xml"
    done ;;
  encrypt)
    for f in "${files[@]}"; do
      gpg --batch --yes --quiet --pinentry-mode loopback "${pass_args[@]}" \
          --symmetric --cipher-algo AES256 --s2k-mode 3 --s2k-digest-algo SHA512 --s2k-count 65011712 \
          -o "$dir/$f.xml.gpg" "$dir/$f.xml"
      echo "encrypted $f.xml.gpg"
    done ;;
  *) echo "usage: $0 decrypt|encrypt" >&2; exit 2 ;;
esac
