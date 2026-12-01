#!/usr/bin/env bash
# Start a throwaway Jellyfin server in Docker with the packaged plugin, and check that its log
# says the plugin loaded. Removes the container and its folders afterwards.
#
#   scripts/load-check.sh <image, such as jellyfin/jellyfin:10.11.9@sha256:...>
#
# Run `just package` first: it reads the one folder under dist/.
set -euo pipefail

[[ $# -eq 1 ]] || { echo "usage: $0 <image>" >&2; exit 2; }
image=$1
root=$(cd "$(dirname "$0")/.." && pwd)

shopt -s nullglob
stages=("$root"/dist/Finly_*)
[[ ${#stages[@]} -eq 1 ]] || { echo "error: expected one dist/Finly_* folder; run just package" >&2; exit 2; }
stage=${stages[0]}
name=$(jq -er .name "$stage/meta.json")
version=$(jq -er .version "$stage/meta.json")

mkdir -p "$root/.scratch"
work=$(mktemp -d "$root/.scratch/load.XXXXXX")
container="finly-load-$$"
cleanup() {
    docker rm -f -v "$container" >/dev/null 2>&1 || true
    # The server writes as root inside the container; remove its files from inside one too.
    docker run --rm -v "$work:/work" --entrypoint /bin/sh "$image" -c 'rm -rf /work/*' >/dev/null 2>&1 || true
    rm -rf "$work"
}
trap cleanup EXIT

mkdir -p "$work/config/plugins/$(basename "$stage")" "$work/cache"
cp -R "$stage/." "$work/config/plugins/$(basename "$stage")/"

echo "Starting $image with $name $version"
docker run -d --name "$container" -v "$work/config:/config" -v "$work/cache:/cache" "$image" >/dev/null

# Jellyfin logs "Loaded plugin: <name> <version>" for each plugin it creates, before startup completes.
loaded="Loaded plugin: $name $version"
for _ in $(seq 1 90); do
    log=$(docker logs "$container" 2>&1)
    if grep -qF "$loaded" <<<"$log"; then
        grep -F "$loaded" <<<"$log"
        echo "ok: $image loaded $name $version"
        exit 0
    fi
    if grep -q "Startup complete" <<<"$log"; then
        break
    fi
    if [[ $(docker inspect -f '{{.State.Running}}' "$container") != true ]]; then
        break
    fi
    sleep 2
done

echo "error: $image did not log '$loaded'. Its log:" >&2
docker logs "$container" 2>&1 | grep -iE -A12 "finly|\[ERR\]|exception" >&2 || docker logs "$container" 2>&1 | tail -50 >&2
exit 1
