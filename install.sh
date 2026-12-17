#!/usr/bin/env bash
# Install cs into a folder on PATH (default ~/.local/bin).
set -eu
dest="${1:-$HOME/.local/bin}"
command -v jq >/dev/null 2>&1 || echo "warning: jq is required (brew install jq)" >&2
mkdir -p "$dest"
install -m 755 "$(cd "$(dirname "$0")" && pwd)/cs" "$dest/cs"
echo "Installed $dest/cs"
case ":$PATH:" in *":$dest:"*) ;; *) echo "Add $dest to your PATH." ;; esac
echo "Next: cs import c1 ~/.claude   (use your current login as profile c1)"
echo "      cs add c2                (add another account)"
