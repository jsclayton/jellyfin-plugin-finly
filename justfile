# Finly for Jellyfin - justfile

set shell := ["bash", "-uc"]

project := "Jellyfin.Plugin.Finly/Jellyfin.Plugin.Finly.csproj"
out := "Jellyfin.Plugin.Finly/bin/Release/net9.0"

# The image the dashboard's plugin page shows. Its source is assets/plugin-image.svg (just render-image).
image := "assets/plugin-image.png"

# The notices of the third-party software the zip ships, which their licences require in every copy.
notices := "THIRD-PARTY-NOTICES.txt"

# The plugin's own licence, which the zip carries too.
licence := "LICENSE"

# The assemblies the plugin ships. Everything else in the build output is Jellyfin's own,
# and must load from the server, not from the plugin's folder.
assemblies := "Jellyfin.Plugin.Finly.dll BouncyCastle.Cryptography.dll"

default:
    @just --list

# Build the plugin (Release). A version (a.b.c) overrides the project file's.
build version="":
    dotnet build {{ project }} -c Release -warnaserror {{ if version == "" { "" } else { "-p:Version=" + version + " -p:AssemblyVersion=" + version + ".0 -p:FileVersion=" + version + ".0" } }}

# Run the tests
test:
    dotnet test Jellyfin.Plugin.Finly.sln

# Clean build output
clean:
    dotnet clean Jellyfin.Plugin.Finly.sln
    rm -rf dist

# Build and zip the plugin with its meta.json (from plugin.json), ready to unzip into Jellyfin's plugins folder
package version="": (build version)
    #!/usr/bin/env bash
    set -euo pipefail
    version="{{ version }}"
    if [[ -z $version ]]; then
        version=$(grep '<Version>' {{ project }} | sed 's/.*<Version>\(.*\)<\/Version>.*/\1/')
    fi
    stage="dist/Finly_${version}.0"
    rm -rf dist
    mkdir -p "$stage"
    for dll in {{ assemblies }}; do
        cp "{{ out }}/$dll" "$stage/"
    done
    scripts/check-paths.sh "$stage"/*.dll
    cp "{{ image }}" "{{ notices }}" "{{ licence }}" "$stage/"
    # Jellyfin keeps the zip's autoUpdate when it installs from a repository, so it must be true.
    jq -n \
        --slurpfile plugin plugin.json \
        --arg changelog "$(scripts/changelog.sh "$version")" \
        --arg timestamp "$(date -u +"%Y-%m-%dT%H:%M:%SZ")" \
        --arg version "${version}.0" \
        --arg assemblies "{{ assemblies }}" \
        --arg image "$(basename "{{ image }}")" \
        '$plugin[0] as $p | {
            category: $p.category, changelog: $changelog, description: $p.description, guid: $p.guid,
            name: $p.name, overview: $p.overview, owner: $p.owner, targetAbi: $p.targetAbi,
            timestamp: $timestamp, version: $version, status: "Active", autoUpdate: true, imagePath: $image,
            assemblies: ($assemblies | split(" "))
        }' > "$stage/meta.json"
    rm -f "jellyfin-plugin-finly-v${version}.zip"
    (cd "$stage" && zip -q -r "../../jellyfin-plugin-finly-v${version}.zip" .)
    echo "Package created: jellyfin-plugin-finly-v${version}.zip (unzip into <jellyfin config>/plugins/Finly_${version}.0/)"

# Start Jellyfin in Docker with the packaged plugin, check it loaded, sign in to its routes as an administrator and a user, and register once. Needs `just package` first.
load image:
    scripts/load-check.sh {{ image }}

# Render assets/plugin-image.svg to the PNG the zip ships (macOS only: it uses AppKit's SVG renderer)
render-image:
    swift scripts/render-image.swift assets/plugin-image.svg {{ image }} 1000

# Publish v<version> as a GitHub release, with the zip, manifest-entry.json and plugin.json. Flags: --dry-run, --allow-branch
release version *flags:
    scripts/release.sh {{ version }} {{ flags }}
