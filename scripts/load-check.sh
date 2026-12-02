#!/usr/bin/env bash
# Start a throwaway Jellyfin server in Docker with the packaged plugin, and check that:
#   - its log says the plugin loaded;
#   - the server finishes starting ("Startup complete") with no [ERR] line that names the plugin;
#   - the plugin's routes answer: GET /Finly/Info and GET /Finly/Admin with no sign-in are 401 (a 404 means they
#     never registered);
#   - the dashboard serves the plugin's page and the script it names.
# Removes the container and its folders afterwards.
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

# Jellyfin logs "Loaded plugin: <name> <version>" for each plugin it creates, then "Startup complete"
# once every service, the plugin's among them, has started.
loaded="Loaded plugin: $name $version"
fail() {
    echo "error: $image: $1. Its log:" >&2
    docker logs "$container" 2>&1 | grep -iE -A12 "finly|\[ERR\]|exception" >&2 || docker logs "$container" 2>&1 | tail -50 >&2
    exit 1
}

started=false
for _ in $(seq 1 90); do
    log=$(docker logs "$container" 2>&1)
    if grep -q "Startup complete" <<<"$log"; then
        started=true
        break
    fi
    if [[ $(docker inspect -f '{{.State.Running}}' "$container") != true ]]; then
        break
    fi
    sleep 2
done

grep -qF "$loaded" <<<"$log" || fail "did not log '$loaded'"
grep -F "$loaded" <<<"$log"
[[ $started == true ]] || fail "did not log 'Startup complete'"
if grep -E '\[ERR\].*(Finly|Jellyfin\.Plugin\.Finly)' <<<"$log" >&2; then
    fail "logged an error that names the plugin"
fi

status=$(docker exec "$container" curl -s -o /dev/null -w '%{http_code}' http://localhost:8096/Finly/Info || true)
[[ $status == 401 ]] || fail "GET /Finly/Info with no sign-in answered '$status', not 401"
echo "ok: GET /Finly/Info with no sign-in answered 401"

status=$(docker exec "$container" curl -s -o /dev/null -w '%{http_code}' http://localhost:8096/Finly/Admin || true)
[[ $status == 401 ]] || fail "GET /Finly/Admin with no sign-in answered '$status', not 401"
echo "ok: GET /Finly/Admin with no sign-in answered 401"

# The dashboard serves a plugin's pages without a sign-in; the page loads its script by the name it gives.
page=$(docker exec "$container" curl -sf 'http://localhost:8096/web/ConfigurationPage?name=Finly' || true)
grep -qF 'data-controller="__plugin/finly.js"' <<<"$page" || fail "did not serve the plugin's page"
script=$(docker exec "$container" curl -sf 'http://localhost:8096/web/ConfigurationPage?name=finly.js' || true)
grep -qF 'Finly/Admin' <<<"$script" || fail "did not serve the page's script"
echo "ok: the dashboard serves the plugin's page and its script"

echo "ok: $image loaded $name $version and started"
