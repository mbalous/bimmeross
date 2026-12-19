#!/usr/bin/env bash
# Tab completion for `dmeflasher` through dotnet-suggest.
#
#   scripts/setup-dotnet-suggest.sh                 # print what is missing and the commands to run
#   scripts/setup-dotnet-suggest.sh --apply         # install dotnet-suggest if needed, register dmeflasher
#   scripts/setup-dotnet-suggest.sh --exe <path>    # register a published dmeflasher instead of the Debug build
#
# Nothing is changed without --apply. The shell hook is never written for you: add this line to ~/.bashrc
# (or ~/.zshrc, using `script zsh`) yourself:
#   eval "$(dotnet-suggest script bash)"
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
exe="$root/tools/DmeFlasher.Cli/bin/Debug/net10.0/dmeflasher"
apply=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --apply) apply=1 ;;
    --exe) exe="$(realpath "${2:?--exe needs a path}")"; shift ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
  shift
done

# dotnet-suggest registers the executable, not the .dll; the app host is built next to it.
if [[ ! -x "$exe" ]]; then
  echo "dmeflasher executable not found: $exe" >&2
  echo "Build it first:  dotnet build tools/DmeFlasher.Cli" >&2
  exit 1
fi

have_tool=0
command -v dotnet-suggest >/dev/null 2>&1 && have_tool=1

if [[ $apply -eq 0 ]]; then
  [[ $have_tool -eq 1 ]] || echo "  dotnet tool install -g dotnet-suggest"
  echo "  dotnet-suggest register --command-path \"$exe\""
  echo "  echo 'eval \"\$(dotnet-suggest script bash)\"' >> ~/.bashrc"
  echo "(dry run; pass --apply to run the first two lines)"
  exit 0
fi

[[ $have_tool -eq 1 ]] || dotnet tool install -g dotnet-suggest
dotnet-suggest register --command-path "$exe"
echo "Registered. Add the shell hook to your profile, then open a new shell:"
echo "  eval \"\$(dotnet-suggest script bash)\""
