# Changelog

`just release <version>` takes the release notes from the section headed `## <version>`. It refuses a version that has no section here, or an empty one.

## 1.2.0

- The plugin can now sign each push it seals, so the app can tell a push from this server's plugin from one sealed by anyone else. Apps that don't ask for this keep getting the current format.

## 1.1.2

- A push that the relay asks the plugin to send again later no longer holds up the pushes for everyone else on the server.
- If the plugin can't read its subscriptions file, it now keeps the file beside a new one and says so on its page. A file written by a later version is left untouched.
- The zip carries `LICENSE`, the plugin's own licence (GPL-3.0-only).

## 1.1.1

- Release builds no longer carry the path of the folder they were built in. The build fails if a packaged DLL still holds one.

## 1.1.0

- The plugin loads on Jellyfin 10.11.9 and later, and on 12.
- The Finly app can ask the plugin what it speaks (`GET /Finly/Info`), and register, renew and remove a sign-in's subscription (`PUT` and `DELETE /Finly/v1/Subscription`), always as that sign-in: never with an API key, and never for another sign-in.
- Subscriptions are kept in one file in the plugin's data folder, and end when their sign-in ends, after 60 days without renewal, or when a person registers more than 25. A server holds at most 10,000. Uninstalling the plugin deletes the file, and from then until the server restarts, the plugin says sending is off and writes nothing.
- New movies, episodes, seasons and series become one batch per burst of adds. The plugin waits until the adds have been quiet for 2 minutes (at most 15 minutes after the first), reads each item again, and works out with Jellyfin's own check which titles each subscribed person may see: their libraries, the parental rating of the item and its series, and blocked and allowed tags. A disabled person gets nothing. Each sign-in gets at most 2 pushes in any hour, 20 minutes apart, and titles held back wait for its next slot.
- Each batch is sent to Finly's relay, `https://getfinly.app/apns`, and nowhere else. The relay is fixed, not a setting: a handle opens only at the relay that made it, so no other relay could send anything. Each sign-in's message is sealed with HPKE to that sign-in's own key, so only its app can open it: the relay and Apple see a handle and a sealed blob, and nothing else leaves the server. Requests go one at a time, a second apart, and never follow a redirect. A subscription the relay says is gone is deleted. A push the relay can't send now is tried again up to 3 times, and its titles then wait for the next slot.
- The plugin has a page in Jellyfin's dashboard, for admins only. It shows how many subscriptions the plugin holds (a count, nothing more), shows Finly's relay, which can't be changed, and lets the admin turn all sending off. With sending off, the plugin tells the app so, takes no new subscriptions and sends nothing, but keeps the subscriptions it has, so turning it back on resumes.
- At start-up, the plugin seals one test message and drops it. If it can't, because a file of its zip is missing, it logs one error that says so.
- The zip carries `THIRD-PARTY-NOTICES.txt`, with the licence of the BouncyCastle library it ships.
