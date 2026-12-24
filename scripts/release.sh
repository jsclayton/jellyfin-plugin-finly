#!/usr/bin/env bash
# Build, test, package and publish one release of the plugin as a GitHub release, with the zip,
# its manifest entry and plugin.json attached. The plugin repository's serving side reads only
# those three assets, never the repository's files.
#
#   scripts/release.sh <version: a.b.c> [--dry-run] [--allow-branch]
#
# --dry-run       does everything but the tag and the release, and prints what it would publish.
# --allow-branch  skips the "on main, and main is pushed" check. Only with --dry-run.
set -euo pipefail

usage() { echo "usage: just release <version a.b.c> [--dry-run] [--allow-branch]" >&2; exit 2; }
fail() { echo "error: $*" >&2; exit 1; }

version="" dry_run=false allow_branch=false
for arg in "$@"; do
    case $arg in
        --dry-run) dry_run=true ;;
        --allow-branch) allow_branch=true ;;
        -*) usage ;;
        *) [[ -z $version ]] || usage; version=$arg ;;
    esac
done
[[ -n $version ]] || usage
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "the version must be a.b.c, such as 0.1.1 (got '$version')"
$allow_branch && ! $dry_run && fail "--allow-branch is for a dry run only"

root=$(cd "$(dirname "$0")/.." && pwd)
cd "$root"
tag="v$version"
jellyfin_version="$version.0"   # Jellyfin compares System.Version values: 0.1.1 is less than 0.1.1.0.
zip="jellyfin-plugin-finly-v$version.zip"

# The tree: clean, and on a main that is pushed, so the tag names a commit GitHub has.
[[ -z $(git status --porcelain) ]] || fail "the working tree is not clean"
git fetch --quiet --tags origin
head=$(git rev-parse HEAD)
if ! $allow_branch; then
    [[ $(git branch --show-current) == main ]] || fail "not on main (a dry run may pass --allow-branch)"
    [[ $head == $(git rev-parse origin/main) ]] || fail "HEAD is not origin/main: pull or push first"
fi

# The version: greater than every v* tag and every release.
existing=$( { git tag --list 'v*'; gh release list --limit 1000 --json tagName --jq '.[].tagName'; } \
    | sed -n 's/^v\([0-9][0-9.]*\)$/\1/p' | sort -u)
if [[ -n $existing ]]; then
    highest=$(sort -V <<<"$existing" | tail -1)
    [[ $(printf '%s\n%s\n' "$highest" "$version" | sort -V | tail -1) == "$version" && $highest != "$version" ]] \
        || fail "$version is not greater than v$highest, the highest tag or release"
fi

# The notes: CHANGELOG.md's section for this version.
notes=$(scripts/changelog.sh "$version")
[[ -n $notes ]] || fail "CHANGELOG.md has no '## $version' section, or it is empty"

just test
just package "$version"

notes_file=dist/release-notes.md
printf '%s\n' "$notes" > "$notes_file"
scripts/manifest-entry.sh "$jellyfin_version" "$zip" "$notes_file" > dist/manifest-entry.json

# The entry must agree with the zip it describes.
jq -e --arg v "$jellyfin_version" --arg zip "$zip" '
    .version == $v and .sourceUrl == $zip and (.checksum | test("^[0-9a-f]{32}$"))
    and (.targetAbi | test("^[0-9]+(\\.[0-9]+){3}$")) and (.changelog | length > 0)
    and (.timestamp | test("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$"))
' dist/manifest-entry.json >/dev/null || fail "dist/manifest-entry.json does not match the zip"
jq -e --arg guid "$(unzip -p "$zip" meta.json | jq -r .guid)" '
    (.guid | test("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")) and .guid == $guid
    and ([.name, .overview, .description, .owner, .category] | all(type == "string" and length > 0))
' plugin.json >/dev/null || fail "plugin.json lacks a package field, or its guid is not the zip's"
unzip -p "$zip" meta.json | jq -e --arg v "$jellyfin_version" '.version == $v and .autoUpdate == true' >/dev/null \
    || fail "the zip's meta.json does not name $jellyfin_version with auto-update on"
# The dashboard shows the image meta.json's imagePath names, from the plugin's folder. Jellyfin keeps
# it when it installs from the repository (PluginManager.ReconcileManifest), so it must be in the zip.
image=$(unzip -p "$zip" meta.json | jq -er '.imagePath // empty') || fail "the zip's meta.json has no imagePath"
unzip -l "$zip" "$image" >/dev/null 2>&1 || fail "the zip's meta.json names $image, which the zip does not hold"
# The licences of the third-party assemblies the zip ships require their notices in every copy.
unzip -l "$zip" THIRD-PARTY-NOTICES.txt >/dev/null 2>&1 || fail "the zip lacks THIRD-PARTY-NOTICES.txt"
# The plugin's own licence (GPL-3.0-only) goes with every copy too.
unzip -l "$zip" LICENSE >/dev/null 2>&1 || fail "the zip lacks LICENSE"

echo
echo "Release $tag, at $head"
echo "  $zip ($(wc -c < "$zip" | tr -d ' ') bytes):"
unzip -Z1 "$zip" | sed 's/^/    /'
echo "  manifest-entry.json:"
sed 's/^/    /' dist/manifest-entry.json
echo "  plugin.json:"
sed 's/^/    /' plugin.json
echo "  notes:"
sed 's/^/    /' "$notes_file"

publish=(gh release create "$tag" "$zip" dist/manifest-entry.json plugin.json
    --target "$head" --title "$tag" --notes-file "$notes_file")
if $dry_run; then
    echo
    echo "Dry run: no tag, no release. It would run:"
    printf '  %q' "${publish[@]}"; echo
    exit 0
fi
"${publish[@]}"
