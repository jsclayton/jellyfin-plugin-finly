# Changelog

`just release <version>` takes the release notes from the section headed `## <version>`. It refuses a version that has no section here, or an empty one.

## Unreleased

- The plugin loads on Jellyfin 10.11.9 and later, and on 12.
- The Finly app can ask the plugin what it speaks (`GET /Finly/Info`), and register, renew and remove a sign-in's subscription (`PUT` and `DELETE /Finly/v1/Subscription`), always as that sign-in: never with an API key, and never for another sign-in.
- Subscriptions are kept in one file in the plugin's data folder, and end when their sign-in ends, after 60 days without renewal, or when a person registers more than 25. A server holds at most 10,000. Uninstalling the plugin deletes the file, and from then until the server restarts, the plugin says sending is off and writes nothing.
- New movies, episodes, seasons and series become one batch per burst of adds. The plugin waits until the adds have been quiet for 2 minutes (at most 15 minutes after the first), reads each item again, and works out with Jellyfin's own check which titles each subscribed person may see: their libraries, the parental rating of the item and its series, and blocked and allowed tags. A disabled person gets nothing. Each sign-in gets at most 2 pushes in any hour, 20 minutes apart, and titles held back wait for its next slot. Nothing is sent yet.
