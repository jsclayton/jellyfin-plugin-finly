# Finly for Jellyfin

A Jellyfin server plugin for [Finly](https://getfinly.app), the Jellyfin app for iPhone, iPad and Apple TV. When new episodes or seasons arrive on your server, the plugin tells the Finly app of each person who can see them, so their notifications arrive sooner than the app's own check would find them.

The plugin sends only sealed, end-to-end encrypted messages, through a relay that cannot read them, and keeps nothing but what each sign-in asks it to. It runs on Jellyfin 10.11.9 and later, and is licensed under GPL-3.0-only (see [LICENSE](LICENSE)).
