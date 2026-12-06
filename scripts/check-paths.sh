#!/usr/bin/env bash
# Fail if a built DLL holds a path from a home folder (/Users/... or /home/...), which would
# publish the building machine's user and folders.
#
#   scripts/check-paths.sh <dll>...
set -euo pipefail

[[ $# -gt 0 ]] || { echo "usage: $0 <dll>..." >&2; exit 2; }

found=0
for dll in "$@"; do
    [[ -f $dll ]] || { echo "error: no such file: $dll" >&2; exit 2; }
    # Deleting the NUL bytes also finds a path stored as UTF-16, as .NET stores string literals.
    paths=$(LC_ALL=C tr -d '\000' < "$dll" | { LC_ALL=C grep -aoE '/(Users|home)/[[:alnum:][:punct:] ]*' || [[ $? -eq 1 ]]; })
    if [[ -n $paths ]]; then
        echo "error: $dll holds a local path:" >&2
        sed 's/^/    /' <<<"$paths" >&2
        found=1
    fi
done
[[ $found -eq 0 ]] || exit 1
echo "No local path in: $*"
