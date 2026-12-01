#!/usr/bin/env bash
# Packages the Windows agent for distribution by the server (served from wwwroot/downloads).
#
# Usage: scripts/package-agent.sh <outDir>
#
# Produces in <outDir>:
#   maiordomus-agent-<version>-win-x64.zip   maiordomus-agent.exe (self-contained, single file),
#                                            hooks.example.json and README.txt
#   agent.json                               { version, file, sha256, size, date }, read by
#                                            /install.ps1 to download and verify the zip
#
# The version is the <Version> of BACK/Maiordomus.Agent/Maiordomus.Agent.csproj. Runs on Linux CI
# and in Git Bash; needs the .NET SDK, sha256sum, and zip or Python 3 to build the archive.

set -euo pipefail

if [[ $# -ne 1 || -z "$1" ]]; then
  echo "usage: $0 <outDir>" >&2
  exit 2
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$root/BACK/Maiordomus.Agent/Maiordomus.Agent.csproj"
rid="win-x64"

mkdir -p "$1"
out="$(cd "$1" && pwd)"

version="$(dotnet msbuild "$project" -getProperty:Version | tr -d '[:space:]')"
if [[ ! "$version" =~ ^[0-9A-Za-z.+-]+$ ]]; then
  echo "package-agent: unexpected version '$version' in $project" >&2
  exit 1
fi

file="maiordomus-agent-$version-$rid.zip"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# Self-contained single-file settings live in the csproj (they apply whenever a runtime is given).
dotnet publish "$project" -c Release -r "$rid" -o "$work/publish" -nologo -v quiet

stage="$work/stage"
mkdir -p "$stage"
cp "$work/publish/maiordomus-agent.exe" "$stage/"
cp "$root/BACK/Maiordomus.Agent/hooks.example.json" "$stage/"
cat > "$stage/README.txt" <<EOF
Maiordomus agent $version (Windows x64)

Recommended: install and update with the one-line installer from your Maiordomus server:

    irm https://<your server>/install.ps1 | iex

Manual install: put maiordomus-agent.exe in a folder on your PATH, then

    maiordomus-agent config set serverUrl https://<your server>
    maiordomus-agent config set token <your token>
    maiordomus-agent doctor
    maiordomus-agent run

When the agent says an update is available, run: maiordomus-agent update

hooks.example.json is a sample for exposing local commands to Claude as tools.
Documentation: docs/AGENT.md in the Maiordomus repository.
EOF
# Windows users open README.txt in Notepad: give it CRLF line endings.
sed -i 's/$/\r/' "$stage/README.txt"

rm -f "$out/$file"
if command -v zip > /dev/null 2>&1; then
  (cd "$stage" && zip -q -X -9 "$out/$file" maiordomus-agent.exe hooks.example.json README.txt)
else
  python=""
  for candidate in python3 python; do
    # The Windows Store alias for python3 exists but only prints a hint: check that it really runs.
    if command -v "$candidate" > /dev/null 2>&1 && "$candidate" -c "import zipfile" > /dev/null 2>&1; then
      python="$candidate"
      break
    fi
  done
  if [[ -z "$python" ]]; then
    echo "package-agent: needs 'zip' or Python 3 to build the archive" >&2
    exit 1
  fi
  (cd "$stage" && "$python" -I -c '
import sys, zipfile
with zipfile.ZipFile(sys.argv[1], "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
    for name in sys.argv[2:]:
        archive.write(name)
' "$(cygpath -w "$out/$file" 2> /dev/null || echo "$out/$file")" maiordomus-agent.exe hooks.example.json README.txt)
fi

sha256="$(sha256sum "$out/$file" | cut -d' ' -f1)"
size="$(wc -c < "$out/$file" | tr -d '[:space:]')"
date="$(date -u +%Y-%m-%dT%H:%M:%SZ)"

cat > "$out/agent.json" <<EOF
{
  "version": "$version",
  "file": "$file",
  "sha256": "$sha256",
  "size": $size,
  "date": "$date"
}
EOF

echo "package-agent: $out/$file ($size bytes, sha256 $sha256)"
