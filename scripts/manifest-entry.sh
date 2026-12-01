#!/usr/bin/env bash
# Print the manifest entry for one release: one element of a Jellyfin plugin repository's
# `versions[]` array (MediaBrowser.Model.Updates.VersionInfo).
#
#   scripts/manifest-entry.sh <version: a.b.c.d> <zip> <changelog file> [timestamp]
#
# `sourceUrl` is the zip's file name, not a URL. The serving side replaces it with an absolute
# URL whose path ends in `.zip` (README, "Publish a release").
set -euo pipefail

if [[ $# -lt 3 || $# -gt 4 ]]; then
    echo "usage: $0 <version a.b.c.d> <zip> <changelog file> [timestamp]" >&2
    exit 2
fi

version=$1 zip=$2 changelog_file=$3
timestamp=${4:-$(date -u +"%Y-%m-%dT%H:%M:%SZ")}
root=$(cd "$(dirname "$0")/.." && pwd)

[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "error: version must be a.b.c.d, got '$version'" >&2; exit 2; }
[[ -f $zip ]] || { echo "error: no zip at $zip" >&2; exit 2; }
[[ -f $changelog_file ]] || { echo "error: no changelog at $changelog_file" >&2; exit 2; }

# Jellyfin checks the download's MD5, as hex, ignoring case (InstallationManager.PerformPackageInstallation).
if command -v md5sum >/dev/null; then
    checksum=$(md5sum "$zip" | cut -d' ' -f1)
else
    checksum=$(md5 -q "$zip")
fi
checksum=$(tr 'A-F' 'a-f' <<<"$checksum")

jq -n \
    --arg version "$version" \
    --rawfile changelog "$changelog_file" \
    --arg targetAbi "$(jq -er .targetAbi "$root/plugin.json")" \
    --arg sourceUrl "$(basename "$zip")" \
    --arg checksum "$checksum" \
    --arg timestamp "$timestamp" \
    '{version: $version, changelog: ($changelog | sub("\\s+$"; "")), targetAbi: $targetAbi,
      sourceUrl: $sourceUrl, checksum: $checksum, timestamp: $timestamp}'
