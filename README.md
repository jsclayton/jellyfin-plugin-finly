# Finly for Jellyfin

A Jellyfin server plugin for [Finly](https://getfinly.app), the Jellyfin app for iPhone, iPad and Apple TV. When new episodes or seasons arrive on your server, the plugin tells the Finly app of each person who can see them, so their notifications arrive sooner than the app's own check would find them.

The plugin sends only sealed, end-to-end encrypted messages, through a relay that cannot read them, and keeps nothing but what each sign-in asks it to and, for each app that asked for signed pushes, a signing key of its own. It runs on Jellyfin 10.11.9 and later, and is licensed under GPL-3.0-only (see [LICENSE](LICENSE)).

## License

Copyright (C) 2026 Code Monkey Labs, LLC.

This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, version 3 of the License only (GPL-3.0-only). See [LICENSE](LICENSE) for the full text.

The licence covers the code. It does not cover the name "Finly" or the Finly logo, which are not licensed.
