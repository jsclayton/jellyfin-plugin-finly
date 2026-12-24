#!/usr/bin/env bash
# Start a throwaway Jellyfin server in Docker with the packaged plugin, and check that:
#   - its log says the plugin loaded;
#   - the server finishes starting ("Startup complete") with no [ERR] line that names the plugin;
#   - the plugin's routes answer: GET /Finly/Info and GET /Finly/Admin with no sign-in are 401 (a 404 means they
#     never registered);
#   - the dashboard serves the plugin's page and the script it names;
#   - signed in, the routes' controllers resolve: after the startup wizard makes an administrator and the script
#     adds a user who isn't one, GET /Finly/Info is 200 for each, and GET /Finly/Admin is 200 for the administrator
#     and 403 for the other user;
#   - a first run works: before anyone registers, info says "registered": false and the plugin's data folder isn't
#     made; the first PUT /Finly/v1/Subscription is 200 and makes that folder and its file; DELETE is 204.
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

# Sign in. The startup wizard's routes are the same on every supported version: GET /Startup/User makes the first
# user, who is the administrator, and POST /Startup/User names it and sets its password.
base=http://localhost:8096
client='MediaBrowser Client="Finly load check", Device="load-check", Version="1.0.0"'
# api <method> <path> <Authorization header> [<JSON body>]: prints the body, then the status on its own line.
api() {
    local args=(-s -X "$1" -H "Authorization: $3" -w '\n%{http_code}')
    [[ $# -ge 4 ]] && args+=(-H 'Content-Type: application/json' -d "$4")
    docker exec "$container" curl "${args[@]}" "$base$2" || true
}
status_of() { tail -n1 <<<"$1"; }
body_of() { sed '$d' <<<"$1"; }
expect() { # expect <status> <answer> <what>
    local got
    got=$(status_of "$2")
    [[ $got == "$1" ]] || fail "$3 answered '$got', not $1: $(body_of "$2" | head -c 300)"
}

# Both users' passwords are made fresh for each run.
admin_password=$(openssl rand -hex 16)
user_password=$(openssl rand -hex 16)
setup="$client, DeviceId=\"finly-load-setup\""
expect 200 "$(api GET /Startup/User "$setup")" "GET /Startup/User"
expect 204 "$(api POST /Startup/User "$setup" "{\"Name\":\"finly-admin\",\"Password\":\"$admin_password\"}")" "POST /Startup/User"
expect 204 "$(api POST /Startup/Complete "$setup")" "POST /Startup/Complete"

# sign_in <user> <password> <device ID> <is an administrator: true|false>: prints the sign-in's Authorization header,
# with its token.
sign_in() {
    local answer token admin
    answer=$(api POST /Users/AuthenticateByName "$client, DeviceId=\"$3\"" "{\"Username\":\"$1\",\"Pw\":\"$2\"}")
    expect 200 "$answer" "POST /Users/AuthenticateByName as $1"
    token=$(body_of "$answer" | jq -er .AccessToken) || fail "signing in as $1 gave no token"
    admin=$(body_of "$answer" | jq -r .User.Policy.IsAdministrator)
    [[ $admin == "$4" ]] || fail "$1's IsAdministrator is '$admin', not $4"
    echo "$client, DeviceId=\"$3\", Token=\"$token\""
}
admin=$(sign_in finly-admin "$admin_password" finly-load-admin true)
expect 200 "$(api POST /Users/New "$admin" "{\"Name\":\"finly-user\",\"Password\":\"$user_password\"}")" "POST /Users/New as finly-admin"
user=$(sign_in finly-user "$user_password" finly-load-user false)
echo "ok: the startup wizard made the administrator finly-admin, and finly-admin added finly-user, who isn't one"

# route <method> <path> <user> <Authorization header> <expected status>
route() {
    expect "$5" "$(api "$1" "$2" "$4")" "$1 $2 as $3"
    echo "ok: $1 $2 as $3 answered $5"
}
route GET /Finly/Info finly-admin "$admin" 200
route GET /Finly/Info finly-user "$user" 200
route GET /Finly/Admin finly-admin "$admin" 200
route GET /Finly/Admin finly-user "$user" 403

# A first run. Jellyfin has made its plugins folder, and the plugin's data folder is made by the first save: until
# then a read finds no subscriptions and makes nothing.
data=/config/plugins/Jellyfin.Plugin.Finly
# registered <Authorization header>: prints what info says of that sign-in's subscription, true or false.
registered() {
    local answer
    answer=$(api GET /Finly/Info "$1")
    expect 200 "$answer" "GET /Finly/Info"
    body_of "$answer" | jq -r .subscription.registered
}
state=$(registered "$user")
[[ $state == false ]] || fail "on a first run, info said registered: '$state', not false"
docker exec "$container" test ! -e "$data" || fail "a read made the plugin's data folder"
echo "ok: on a first run, info says finly-user isn't registered, and the plugin's data folder isn't made yet"

# The first register. The handle and the public key are made up, and nobody's: 105 bytes of 7 and 32 bytes of 9.
handle=$(printf 'BwcH%.0s' $(seq 1 35))
key="$(printf 'CQkJ%.0s' $(seq 1 10))CQk"
body=$(jq -cn --arg handle "$handle" --arg key "$key" '{handle: $handle, publicKey: $key, blobVersions: [1]}')
answer=$(api PUT /Finly/v1/Subscription "$user" "$body")
expect 200 "$answer" "PUT /Finly/v1/Subscription as finly-user"
docker exec "$container" test -f "$data/subscriptions.json" || fail "the first register made no subscriptions file"
state=$(registered "$user")
[[ $state == true ]] || fail "after the first register, info said registered: '$state', not true"
echo "ok: PUT /Finly/v1/Subscription as finly-user answered 200, and made the plugin's data folder and its file"

# Remove it again, so the server holds nothing to send to.
expect 204 "$(api DELETE /Finly/v1/Subscription "$user")" "DELETE /Finly/v1/Subscription as finly-user"
state=$(registered "$user")
[[ $state == false ]] || fail "after the remove, info said registered: '$state', not false"
echo "ok: DELETE /Finly/v1/Subscription as finly-user answered 204"

if docker logs "$container" 2>&1 | grep -E '\[ERR\].*(Finly|Jellyfin\.Plugin\.Finly)' >&2; then
    fail "logged an error that names the plugin"
fi

echo "ok: $image loaded $name $version and started"
