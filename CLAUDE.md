# CLAUDE.md

Guidance for coding agents working in this repository.

## What this is

Finly for Jellyfin: a Jellyfin server plugin that tells the Finly app about new episodes and seasons. It sends sealed messages through a relay that cannot read them. `docs/protocol/PROTOCOL.md` is the contract between the plugin, the relay and the app; the plugin implements its § 11 (the routes) and § 12 (subscriptions and sending). The test vectors in `docs/protocol/vectors/` are the bytes the plugin's code must match.

- `Jellyfin.Plugin.Finly/`: the plugin, `net9.0`, built against Jellyfin 10.11.9 (`targetAbi` 10.11.9.0). One DLL runs on Jellyfin 10.11.9 and later, and on 12.x, whose .NET 10 loads a `net9.0` assembly unchanged. Don't build against an older Jellyfin package: `IUserManager.Users` became `GetUsers()` in 10.11.9, and a build against an older one fails on newer servers.
- `Jellyfin.Plugin.Finly.Tests/`: xUnit tests.
- `plugin.json`: the package fields for the release zip and the plugin repository's manifest. Its `guid` and `name` must match `Plugin.cs` (a test checks).
- `assets/plugin-image.svg` and its PNG: the dashboard's plugin tile. `just render-image` (macOS) renders the PNG; commit both.
- `scripts/`: the release scripts, the load check, the check for local paths in the built DLLs and the image renderer.
- `CHANGELOG.md`: one `## a.b.c` section per release.

Warnings are errors in both projects. Jellyfin's own packages are referenced with `<ExcludeAssets>runtime</ExcludeAssets>`: the server provides them. A third-party assembly the plugin ships goes in the justfile's `assemblies` list, and its licence notice in `THIRD-PARTY-NOTICES.txt`, which the zip carries.

## Commands

```sh
just build          # dotnet build, Release, warnings as errors
just test           # dotnet test
just package        # the release zip, with meta.json, the image and the notices, in dist/
just load <image>   # start that Jellyfin image in Docker with the packaged plugin, check it loaded, sign in to its routes, and register once
```

## Checks

Every pull request must pass these before it merges (a ruleset on `main` requires them):

- `PR Title` (`.github/workflows/pr-title.yml`): a Conventional Commit with a lowercase subject, at most 92 characters. It becomes the squash commit on `main`.
- `build`, `test` and `load` (`.github/workflows/ci.yml`). `load` packages the plugin and checks it loads on the oldest supported Jellyfin, the newest 10.11 and the newest 12: its routes refuse a request with no sign-in (401), and, after the startup wizard and a second user who isn't an administrator, `GET /Finly/Info` answers 200 for each user and `GET /Finly/Admin` answers 200 for the administrator and 403 for the other. Then a first run: `info` says the user isn't registered and the plugin's data folder isn't made yet, the first register answers 200 and makes it, and a remove answers 204. Every image is pinned by digest; when a newer Jellyfin ships, move its pin up in a pull request.
- `review`: a commit status set by a reviewer who didn't write the change.

Pin every action, image and package to an exact version.

## How work lands

- Work on a branch, open a pull request, and land it by squash merge. Nothing is pushed to `main` directly, and nothing makes a merge commit.
- Run `just build` and `just test` before you push.
- **A release happens only on the maintainer's word, each time,** with `just release <a.b.c>` (try `--dry-run` first). Releases auto-update onto other people's servers, so nothing releases from a merge.

## Public text

This repository is public. Nothing below may appear in any commit, pull request, issue, comment, doc or code:

- session links, agent names, or notes passed between agents;
- ticket numbers or links from any tracker but this repository's own issues;
- real server names or addresses, device identifiers, or anything from a private repository or tool;
- secrets: tokens, passwords, keys, auth headers. The keys in `docs/protocol/vectors/` are test keys made from fixed labels, and nothing else is.

The plugin itself never holds a key but the sender keys `PROTOCOL.md` § 9 describes. It never holds a diagnostics address, or anything that sends data about a server beyond what `PROTOCOL.md` says it sends.
