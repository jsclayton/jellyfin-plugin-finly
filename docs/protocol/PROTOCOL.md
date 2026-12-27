# The push protocol

Version 1. This document is the contract between three parts:

- **The relay**: the [blind-apns-relay](https://github.com/jsclayton/blind-apns-relay) library, a stateless Cloudflare Worker. It turns an app's APNs token into a sealed **handle**, and forwards encrypted **blobs** to Apple as background pushes. It knows nothing of Jellyfin or Finly. Finly's instance runs the library at a pinned tag, with Finly's settings (§ 18). It answers at `https://getfinly.app/apns`.
- **The plugin** (`jellyfin-plugin-finly`): a Jellyfin plugin. It keeps one **subscription** per sign-in, watches the library, and sends the relay one batch per burst of new content. To the relay, it is a **sender**.
- **The app** (Finly): proves itself to the relay with App Attest, registers each sign-in with its server's plugin, and opens the blob when a push wakes it.

**The relay's part is in the library.** Its seal, challenge, attested key and handle, its routes, its provider token, its push route, its limits, its versions, what it keeps and its configuration are in the library's protocol at the tag this instance runs: [`docs/protocol/PROTOCOL.md` at `v1.0.0`][relay]. "Relay § N" below means § N of that document. Its §§ 1 to 8 have the numbers they had here.

**This document keeps Finly's part:** how Finly uses the relay (§§ 1 to 8), the blob (§ 9), the message inside it (§ 10), the plugin's routes (§ 11), the plugin's sending (§ 12) and the app (§ 13), with Finly's limits, versions and privacy (§§ 14 to 16), its vectors (§ 17) and its instance's settings (§ 18). The section numbers are the ones the plugin and the app cite. The test vectors in `vectors/` hold the blob's bytes, and `gen/` makes them (§ 17).

[relay]: https://github.com/jsclayton/blind-apns-relay/blob/v1.0.0/docs/protocol/PROTOCOL.md

## Contents

- [§§ 1 to 8. How Finly uses the relay](#1-to-8-how-finly-uses-the-relay)
- [§ 9. The blob](#9-the-blob)
- [§ 10. The message inside the blob](#10-the-message-inside-the-blob)
- [§ 11. The plugin's routes](#11-the-plugins-routes)
- [§ 12. The plugin: subscriptions and sending](#12-the-plugin-subscriptions-and-sending)
- [§ 13. The app](#13-the-app)
- [§ 14. Limits](#14-limits)
- [§ 15. Versions](#15-versions)
- [§ 16. What each part sees, keeps and logs](#16-what-each-part-sees-keeps-and-logs)
- [§ 17. Test vectors](#17-test-vectors)
- [§ 18. Finly's instance](#18-finlys-instance)

## How it fits together

```
app ──challenge, attest, mint──▶ relay          (App Attest; the app gets handles)
app ──info, register, remove───▶ plugin         (over the person's own Jellyfin sign-in)
plugin ──push {handle, blob}×n─▶ relay ──▶ Apple ──▶ the device (a background push)
```

1. **Mint.** Only when a sign-in on the device needs a handle (§ 13), the app asks the relay for a challenge, proves with App Attest that it is a real copy of a listed app, and sends its APNs token. The relay answers with handles: the token, the app ID, the APNs environment and an expiry, sealed under the relay's own key. The relay stores nothing.
2. **Register.** For each sign-in with new-content notifications on, on a server whose plugin answers `info`, the app makes an X25519 key pair and sends the plugin `{handle, public key}`. The plugin files it under that sign-in's user and device.
3. **Send.** When new content goes quiet, the plugin works out who may see it, encrypts a small message to each subscription's public key, and posts one batch of `{handle, blob}` pairs to the relay.
4. **Forward.** The relay opens each handle, sends one background push per APNs token, answers each pair, and forgets the request.
5. **Wake.** The app finds the key the blob opens with, and runs its normal check for the current person, with the message's IDs as a hint.

## 1 to 8. How Finly uses the relay

The relay's §§ 1 to 8 define it, under the same numbers:

| § | Relay § |
|---|---|
| 1 | Conventions |
| 2 | The relay seal, its rotation (2.1), and deployments and rollbacks (2.2) |
| 3 | The challenge |
| 4 | The attested key |
| 5 | The handle |
| 6 | The relay's routes: challenge, attest, mint, and client data (6.4) |
| 7 | The APNs provider token |
| 8 | The relay's push route: the request, the answer, what the relay does, and what it sends to Apple |

What those sections leave to the app and its senders, Finly settles here.

- **Times.** The relay's JSON and byte layouts use Unix seconds (relay § 1). The plugin's JSON uses ISO 8601 UTC strings, as Jellyfin does.
- **The base** is Finly's instance, `https://getfinly.app/apns`. The plugin posts nowhere else (§ 11.1), and the app mints nowhere else.
- **One App Attest key per install**, not one per sign-in. The relay knows no accounts, so the install is App Attest's "user". More keys would cost more calls to Apple and raise Apple's count of keys per device, for nothing.
- **The app always asks for 20 handles** (relay § 6.4), the most a mint seals, and keeps only the ones it needs. So the relay never learns how many sign-ins on a phone have notifications on. A phone with more than 20 such sign-ins mints twice. The app never asks for another count.
- **One handle per sign-in.** Every mint seals a fresh IV, so two handles for the same token never match, and no two servers hold the same handle. The plugin holds the handle; only the relay can open it.
- **What the app does with `attest`'s answers** is relay § 6.1's guidance: every answer but `200` ends the key, except that the same body may be sent again while the challenge has time left. As Apple documents App Attest, an `attestKey` error other than `serverUnavailable` means a new key. That is still to confirm on a device.
- **The plugin is the relay's sender.** Relay § 8.2 recommends what a sender does with each answer; § 12.6 is what the plugin does, subscription by subscription: `gone` deletes the subscription, `refused` drops the blob and keeps the subscription, `again` sends the pair again after `retryAfter`.
- **Which sign-ins share a phone.** The relay's answers never say (relay § 8.3). Inside the send window, a duplicate takes its first pair's answer, so Apple's answers for one token reach every subscription on that phone together: a `410` when the app is deleted, a `429 TooManyRequests`, a `BadDeviceToken`. A plugin that watched for subscriptions that always fail together could guess, over time, that they share a phone. That needs rare events, and mostly comes once the phone is gone.
- **A deleted app's subscription.** Apple accepted pushes to a deleted app's token for at least 12 minutes after the uninstall, so a dead subscription costs a few wasted pushes before it is `gone`. The handle's 30 days and the plugin's 60 days without renewal (§ 12.2) are the backstops.
- **A seal key rotation** (relay § 2.1) keeps the previous secret for 35 days: in that time every app renews its handles (at 20 days, § 13) and registers them again. **An emergency rotation** drops the previous secret at once: every handle answers `gone`, the plugins delete those subscriptions, and each app registers again at its next daily `info` check (§ 13).
- **A deployment that drops Finly's app from `APP_IDS`**, or a rollback that brings back older secrets, ends every subscription on every server at the first push (relay § 2.2). So check `APP_IDS` and the key IDs before every deployment (relay § 2.2), and roll back only code, never the secrets.
- **Sizes with Finly's blob.** A v1 blob (481 bytes, § 9) makes a 689-byte APNs payload (relay § 8.4). 100 pairs of v1 blobs make about 80 KB of push request, well inside the relay's 512 KB.

## 9. The blob

The blob is what the plugin encrypts to one subscription's public key. The relay and Apple carry it and can't read it. The relay never looks inside it; this section is between the plugin and the app.

There are two versions. The app says at `register` which ones it can open, and the plugin seals the one the subscription agreed (§ 11.2). **Version 2 is signed:** the plugin seals it with a **sender key** of its own as well as to the app's key, so the app can tell a push from this server's plugin from one sealed by anyone else. Version 1 is sealed to the app's key alone.

**HPKE** ([RFC 9180](https://www.rfc-editor.org/rfc/rfc9180)), single-shot:

| | Version 1 | Version 2 |
|---|---|---|
| Mode | Base (`0x00`) | Auth (`0x02`), with the subscription's sender key |
| KEM | DHKEM(X25519, HKDF-SHA256), `0x0020` | the same |
| KDF | HKDF-SHA256, `0x0001` | the same |
| AEAD | ChaCha20-Poly1305, `0x0003` | the same |
| `info` | the UTF-8 of `finly/push/v1` | the UTF-8 of `finly/push/v2` |
| AAD | the blob's version byte, `0x01` | the blob's version byte, `0x02` |

Why this suite: CryptoKit names it (`HPKE.Ciphersuite.Curve25519_SHA256_ChachaPoly`); its keys and `enc` are 32 bytes; and ChaCha20-Poly1305 is constant time in software, where BouncyCastle's AES isn't hardware-backed on ARM servers (Raspberry Pis, ARM NAS boxes).

**The blob**, in both versions exactly 481 bytes (642 characters):

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | blob version, `0x01` or `0x02`. It fixes the mode, the suite, `info` and AAD, so no suite IDs go in the clear |
| 1 | 32 | `enc`: the sender's ephemeral X25519 public key |
| 33 | 448 | ciphertext of the 432-byte message (§ 10), with its 16-byte tag |

- **Each blob is one `Seal`** with a new ephemeral key. A blob is never reused for another subscription.
- **No key hint in the clear.** The app tries each of its push keys (§ 13). A hint would save a few X25519 operations and let the relay and Apple link pushes by key.
- **Every blob is the same size**, in either version, so its size says nothing about how much changed.
- **The sender key** is an X25519 key pair the plugin makes for one subscription (§ 11.2). The app gets its public half in `register`'s answer. In Auth mode, the plugin mixes a second X25519 output, of the sender's private key and the app's public key, into the blob's key, so sealing a blob that opens takes that private key, or the app's own. The sender's public key isn't in the blob.
- **An all-zero X25519 output is refused** (RFC 9180 § 7.1.4): the one in Base mode, and each of the two in Auth mode.
- **What a signed blob proves depends on the register.** On a connection to the server without encryption, someone who can only read it can't seal a version 2 blob the app accepts. Someone who can change what passes could still swap the keys at the register, so that the app takes theirs for the plugin's. An encrypted connection (`https`) prevents that.
- **The plugin's sender** is RFC 9180's Base and Auth modes built on BouncyCastle's X25519, HKDF and ChaCha20-Poly1305 (BouncyCastle's C# library has no HPKE). It is checked against RFC 9180's official vectors, sender side included, and against `vectors/blob.json`. The plugin only seals; opening exists in its tests.
- **The app** opens with CryptoKit's `HPKE.Recipient`.

A blob that fails to open is refused, whatever the reason: a changed byte anywhere, a wrong key, another sender, or an unknown version. A version 1 blob whose first byte is changed to `0x02` doesn't open, and neither does a blob sealed in Base mode with version 2's `info` and AAD.

## 10. The message inside the blob

**Layout v1**, exactly 432 bytes:

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | message version, `0x01` |
| 1 | 1 | flags. Bit 0, **many**: more titles changed than a message lists. Other bits: senders set 0, readers ignore |
| 2 | 4 | `firstAddedAt`, u32: when the first of these items was added |
| 6 | 4 | `sealedAt`, u32: when the plugin sealed this blob |
| 10 | 1 | `count`, 0 to 24. `0` when **many** is set |
| 11 | 17 × count | the titles, each: kind (`u8`, `1` series, `2` movie), then the Jellyfin item ID (16 bytes) |
| 11 + 17 × count | to 432 | zeros |

- **A title is a series or a movie.** An added episode or season is listed as its series' ID. Nothing else is listed: no titles, no names, no episode IDs.
- **Item IDs** are Jellyfin's GUIDs as the 16 bytes of their 32-hex-digit form, in order. In .NET that is `Guid.ToByteArray(bigEndian: true)`, **not** `ToByteArray()`, whose first three fields are little-endian.
- **At most 24 titles.** Past that, the plugin sets **many** and lists none: the app checks everything anyway.
- **The times** let the app measure how long after the add a push arrived, and ignore a stale message (§ 13).
- A reader refuses a message that isn't 432 bytes, has an unknown message version, has a `count` over 24, sets **many** with titles, has a kind other than 1 or 2, or has non-zero padding. A refused message is no hint: the app still runs its check.
- **A new kind of title is a new message version.** A v1 reader refuses the whole message on an unknown kind, so a sender never adds a kind under v1. Only the flags may grow under v1, because readers ignore unknown bits.
- `vectors/blob.json` gives a sealed blob around each kind of refused message, and the GUID trap above as bytes.

## 11. The plugin's routes

Every route runs **under the caller's own Jellyfin sign-in** (the usual `Authorization: MediaBrowser … Token="…"` header). A request made with an API key has no sign-in and is refused, `403 not_a_sign_in`.

**The sign-in is the token's device row, never the header's `DeviceId`.** Jellyfin fills its `DeviceId` from the header when the header has one, and never compares it with the token's row, so a client could name another sign-in of the same user. So the plugin finds the row by the request's token, `IDeviceManager.GetDevices(new DeviceQuery { AccessToken = <the request's token> })`, and takes the user ID, the `DeviceId` and the row's own `Id` from that row. Nothing comes from the body or from the header's `DeviceId`. So a sign-in can only see and change its own subscription. No row for the token: `401`.

Errors are JSON, `{"error": "<code>"}`. Bodies are at most 4 KB.

### 11.1 `info`: is the plugin here, and what does it speak

```
GET /Finly/Info

200 {
  "version": "1.2.0",
  "protocols": [1],
  "enabled": true,
  "relay": "https://getfinly.app/apns",
  "blobVersions": [1, 2],
  "subscription": {"registered": true, "blobVersion": 2, "expiresAt": "2027-01-30T19:01:40Z",
                   "senderPublicKey": "<base64url, 32 bytes>"}
}
```

`subscription` is what `register` answered (§ 11.2), so it has a `senderPublicKey` only for a version 2 subscription. A version 2 subscription **without** one has lost its sender key (§ 12.1), or this server can't seal version 2 now. Either way, the plugin sends it nothing until the app registers again. The app checks for that, and compares the key with the one it holds (§ 13).

`subscription` is `{"registered": false}` when this sign-in has none, including when the stored subscription belongs to an earlier device row with the same `DeviceId` (§ 12.2).

- **This route is never versioned**, so any app can ask any plugin. Later versions only add fields.
- `protocols`: the route versions this plugin serves (`/Finly/v<N>/…`).
- `blobVersions`: the blob versions the plugin seals (§ 9). It tries each at start-up, and lists 2 only when this server can seal it.
- `enabled`: `false` when the server's admin has turned sending off, or when a later version of the plugin wrote its data file (§ 12.1). The app then doesn't register.
- `relay`: the relay base the plugin posts to, in **normal form**: `https`, the scheme and host in lowercase, no default port, no trailing slash, no query or fragment. **The plugin's relay is fixed at Finly's relay**, `https://getfinly.app/apns`, and `relay` reports it: no setting changes it, and the admin page shows it as information only. A handle opens only at the relay that sealed it, so a fixed relay is the only one that could send anything. **The app still registers only when this equals, in the same normal form, the relay it mints from**, so a later plugin or app that names another relay never registers a handle it can't use.
- A server without the plugin answers `404`. The app then polls, as before.

### 11.2 `register`: create or renew this sign-in's subscription

```
PUT /Finly/v1/Subscription
{"handle": "<base64url>", "publicKey": "<base64url, 32 bytes>", "blobVersions": [1, 2]}

200 {"registered": true, "blobVersion": 2, "expiresAt": "2027-01-30T19:01:40Z",
     "senderPublicKey": "<base64url, 32 bytes>"}
```

An app that can open only version 1 sends `"blobVersions": [1]`, and its answer has no `senderPublicKey`:

```
200 {"registered": true, "blobVersion": 1, "expiresAt": "2027-01-30T19:01:40Z"}
```

- `blobVersions`: the blob versions the app can open with this key. The plugin picks the highest it also seals, and stores it.
- `senderPublicKey`: the public half of the subscription's sender key (§ 9), only when version 2 is agreed.
- **Each version 2 subscription has a sender key pair of its own,** and keeps it through its renewals. A second `PUT` from the same device row that agrees version 2 gets the same `senderPublicKey`, whatever handle and public key it brings. So an answer that is lost does no harm: the app asks again. A `PUT` from a new device row gets a new pair. One that agrees version 1 drops the pair, and going back to version 2 makes a new one.
- **Creating and renewing are the same call.** A sign-in has at most one subscription. A second `PUT` from the same device row replaces the handle, the public key and the blob version, keeps the creation date, and sets the renewal date to now. A `PUT` from a new device row with the same user and `DeviceId` (a new sign-in on the same phone) replaces the old subscription as a new one.
- `expiresAt` is the renewal date plus 60 days.

| Status | Code | When | What the app does |
|---|---|---|---|
| 400 | `bad_request` | Not JSON, or a field missing or of the wrong type | Nothing until the next renewal: it's a bug |
| 400 | `bad_handle` | Not base64url, or under 30 or over 1,024 bytes | The same |
| 400 | `bad_public_key` | Not exactly 32 bytes, or a key whose X25519 output is all zeros | The same |
| 401 | | The sign-in has ended | The app's own flow for an ended sign-in |
| 403 | `not_a_sign_in` | An API key, not a person's sign-in | Never registers that sign-in |
| 409 | `no_common_blob_version` | No blob version in common. The answer adds `"blobVersions": [the plugin's]` | Doesn't register; asks again after an app or plugin update |
| 503 | `disabled` | The admin has turned sending off, or a later version of the plugin wrote its data file (§ 12.1) | Tries again at the next daily `info` |
| 503 | `full` | The server holds 10,000 subscriptions | Tries again at the next daily `info` |
| other, or no answer | | | Tries again at the next daily `info` |

### 11.3 `remove`

```
DELETE /Finly/v1/Subscription

204
```

Removes this sign-in's subscription. It answers `204` when there was none, too, and also while the admin has turned sending off. When a later version of the plugin wrote its data file (§ 12.1), it answers `503 disabled`: that file may still hold this sign-in's subscription, so the app keeps the removal and asks again. If it fails, the device-row check (§ 12.2) ends the subscription once the sign-in ends.

## 12. The plugin: subscriptions and sending

### 12.1 What it stores, per subscription

In the plugin's own data file, written atomically, never logged:

| Field | |
|---|---|
| user ID | the Jellyfin user |
| device ID | the sign-in's Jellyfin `DeviceId` |
| device row ID | the sign-in's device row's internal `Id`, an integer: which sign-in on that `DeviceId` registered |
| handle | as the app sent it |
| public key | 32 bytes |
| blob version | the one chosen at register |
| sender's private key | 32 random bytes, for a version 2 subscription only (§ 9) |
| created | when it was first registered |
| renewed | when it was last registered |

Never the app's private key, and never an APNs token: the plugin can't read one. The sender's private key is the plugin's own. It is in the data file only (and in one kept aside, below), which on Linux and macOS only the server's own account may read. It is never logged, and no route gives it to anyone, an admin included. It goes from the data file when its subscription goes. Everything else (pending items, send times, re-sends) lives in memory and goes with a restart, which at worst costs one push too many or one too few.

**A data file the plugin can't read is never written over.** There are two cases, and the file's version is judged before its rows:

- **A later version of the plugin wrote it** (the server went back to an earlier one). The plugin leaves the file as it is, holds no subscriptions and sends nothing, until it is updated and the server restarts. `info` then answers `enabled: false` and `registered: false`.
- **Anything else it can't read.** The plugin renames the file to `subscriptions.json.unread`, beside its own, and starts with none (§ 12.2, 6). One such file is kept, the newest. It can keep the sender's private keys of subscriptions that have ended, until a newer one replaces it or the plugin is removed. Nothing is sealed with them again. If the rename fails, the plugin writes nothing, and tries again at the next call.

**A version 2 subscription with no usable sender key** is not a damaged row, and the file is read as usual. The plugin seals nothing for that subscription, in either version, and `info` shows it without a `senderPublicKey`. Its app's next register makes a new key pair. This is what an earlier version of the plugin leaves behind (§ 15).

Removing the plugin removes its data file, whichever version wrote it, and the file kept beside it.

### 12.2 When a subscription goes

1. The app removes it (§ 11.3): the switch turned off, a sign-out, the sign-in removed from the app.
2. **The sign-in is gone from the server.** Before every send, the plugin asks Jellyfin for the device row: `IDeviceManager.GetDevices(new DeviceQuery { UserId, DeviceId })`, and keeps only a row whose `Id` is the stored device row ID. No such row, no subscription. Signing in again on the same `DeviceId` makes a new row with a new `Id`, so it doesn't revive a subscription that a revocation ended: only that new sign-in's own `PUT` does. Every way a sign-in ends deletes its row: a sign-out, an admin deleting the device, a password change or set, a user deleted or disabled. Events (`SessionEnded`, `UserDeleted`, `UserPasswordChanged`, `UserUpdated`) may start the same check early, but the row is the truth: events miss a revocation made while no session is live (after any restart), and `SessionEnded` names every user on the `DeviceId`. This relies on Jellyfin keeping a row's `Id` across upgrades. If a database migration ever renumbered the rows, every subscription on that server would fail the check at its next send and be deleted, and each app would register again at its next daily `info` check: a day of missed hints, failing safe. The plugin's checks against each Jellyfin version confirm that `Id`s survive an upgrade.
3. The relay answers `gone`.
4. **60 days without renewal**, checked before every send and once a day.
5. The user is deleted.
6. **The plugin can't read its data file,** and a later version didn't write it (§ 12.1). Every subscription in it ends here, and each app registers again at its next daily `info`.

A per-user cap keeps a person's subscriptions finite: when a user registers a 26th sign-in, the one renewed longest ago goes. One user with more than 25 sign-ins that have notifications on churns: each evicted sign-in finds `registered: false` at its next daily `info` check, mints and registers, and evicts another. That costs those phones a mint and a register a day, and some hints. It is rare and bounded.

### 12.3 Hearing an add, and waiting for quiet

- The plugin listens to `ILibraryManager.ItemAdded` for movies, episodes, seasons and series, and keeps each item ID in the current **burst**.
- An `ItemUpdated` for an item in the burst counts as activity too: it is how a rating or tags arrive after the add.
- **A burst ends after 120 seconds with no activity**, or **15 minutes after its first add**, whichever comes first. The cap means a long scan still notifies.

At the add, an item's rating and tags aren't read yet: an R movie looks visible to a user capped at PG-13. That is why visibility is judged when the burst ends (§ 12.4), not at the add.

### 12.4 At the end of a burst

1. Read each item again with `ILibraryManager.GetItemById`. An item that is gone is dropped.
2. For each subscription:
   1. Skip it if sending is off, or if it has expired (§ 12.2, 4).
   2. Check its device row (§ 12.2, 2). No row: delete it.
   3. Find the user. Skip a disabled user (`User.HasPermission(PermissionKind.IsDisabled)`): a lockout disables a user without ending their sign-ins.
   4. **Visibility:** keep the items for which `item.IsVisibleStandalone(user)` is true. That one call covers library access, the parental rating (the item's and its parents'), and blocked and allowed tags, on Jellyfin 10.11 and 12.
   5. Turn the kept items into titles (an episode or season becomes its series), and add them to the subscription's pending titles.
3. Send each subscription whose pending titles aren't empty and that isn't held (§ 12.5).

### 12.5 Pacing

A subscription gets **at most 2 pushes in any 60 minutes, at least 20 minutes apart.** Apple's guidance for background pushes is "no more than two or three per hour". Only a push the relay accepted counts.

**A subscription is held** while any of these is true, and sent at the first moment none is:

- its pacing slot hasn't come;
- the relay asked for it again, and that wait isn't over (§ 12.6);
- it is parked, and its daily try hasn't come.

A subscription that is held keeps its pending titles, and later bursts add to them. When its time comes, § 12.4's checks run again (sending is on, the device row is there, the user isn't disabled), and its message is built then, from the titles pending then.

**Parking.** A **strike** is an `again` from the relay for a subscription when the relay has given another subscription a real answer (`accepted`, `gone` or `refused`) in the same request, or at any time since this subscription was last sent: the relay works, and the trouble is this subscription's own. An `again` with no such answer is no strike, and neither is a request with no usable answer (§ 12.6, step 5): they add none and clear none. So the only subscription on a server is never parked, and nobody is while the relay answers no one.

- A subscription is **parked** when a strike comes 24 hours or more after its first strike, with no real answer of its own in between.
- A parked subscription is tried once every 24 hours: one send, and no re-send.
- It keeps its pending titles, and it is a subscription like any other: it is counted, and it ends only as § 12.2 says, never for being parked.
- A real answer of its own clears the strikes and ends the parking.
- "Since it was last sent" is counted, not timed: the plugin counts the relay's real answers, and each subscription remembers the count at its last send. A clock change makes no strike and hides none.
- Strikes, parking and that count are kept in memory, for the handle. A restart forgets them, and a register that brings a new handle starts clean.

**The clock.** These waits are read off the server's clock. A time the plugin recorded that is later than now (the clock went back) counts as now from then on. So a clock change parks nobody early, and holds a subscription for at most the wait it was in: an hour of pacing, or a day of parking.

### 12.6 Sending a batch

1. For each subscription to send: build its message (§ 10) from its pending titles, in the order they were first added. `firstAddedAt` is the earliest add among them, `sealedAt` is now. Seal it (§ 9) to the subscription's key.
2. Put the pairs in requests of up to 100 pairs and at most 512 KB of body, and send the requests **one at a time**, to Finly's relay only (§ 11.1). No pair is posted twice. The plugin never posts to an address a client supplied, and never follows a redirect. Timeout: 60 seconds.
3. **Pace the requests:** start each at least 1 second after the previous one ended, in this batch or an earlier one. A `retryAfter` of 0 still waits that second. That keeps a plugin under the relay's per-address limit (§ 14.2).
4. **Apply each request's answers when they arrive,** before the next request starts and before any wait. An answer that has been applied stays applied, whatever becomes of the later requests: a failure, or the server stopping. For each answer:
   - `accepted`: clear the subscription's pending titles, and count the push for pacing.
   - `gone`: delete the subscription.
   - `refused`: drop the blob, clear the pending titles, keep the subscription. Keeping the titles would rebuild the same refused blob at every slot; the app's own check finds the content anyway.
   - `again`: drop the blob, **keep the pending titles**, and send the subscription again `retryAfter` seconds after the answer arrived. The relay was busy, not wrong, so nothing here counts as a push for pacing.
     - **Nothing else waits for it.** If `retryAfter` is at most 5 seconds, the plugin waits for it, once the batch's other requests have gone, and sends again in the same run. If it is longer, the subscription is held until then (§ 12.5) and the run ends without it: a burst that ends meanwhile is sent at once.
     - **What is sent again is built anew:** step 1 again, from the pending titles as they are then, sealed then, after § 12.4's checks. Titles added meanwhile are in it.
     - **At most 3 re-sends.** After the third, or at once when `retryAfter` is more than 1,200 seconds, the titles wait for the subscription's next slot, 20 minutes on, and the count starts again there.
     - A parked subscription (§ 12.5) isn't sent again: its next try is a day later.
   - Any other string: `again`.
5. **The request as a whole:**
   - An `answers` array whose length isn't the request's number of pairs, or an answer that isn't JSON: `again` for every pair, with `retryAfter` 60.
   - No connection, a timeout, a 5xx (including Cloudflare's error 1102 when a request runs out of CPU), Cloudflare's 429 or 1027: `again` for every pair, with `retryAfter` 60.
   - After either of those, the batch's other requests still go. One request that fails doesn't hold up the pairs after it.
   - `404 unknown_version` or `404 not_found`: the relay doesn't serve this route version. Send nothing more, drop the batch, keep every subscription, and keep the pending titles for each subscription's next slot. Check the relay's versions again before the next batch (§ 15).
   - `400`, `405` or `413`: the plugin's bug. Drop the batch and keep the subscriptions.

A dropped blob loses only a hint. The app's own background refresh still finds the content.

**Every callback the plugin registers catches everything** (event handlers, timers, hosted services), in a method that names no Jellyfin member. An exception that escapes on a timer or event thread stops the whole Jellyfin server.

## 13. The app

- **The app contacts the relay only when a sign-in needs a handle.** It calls `challenge`, `attest` or `mint` only when at least one sign-in on the device has new-content notifications on **and** its server's `info` (§ 11.1) lists protocol 1 **and** says `enabled: true`. A server whose admin has turned sending off counts for nothing. Otherwise it sends the relay nothing: not at launch, not at sign-in, not when the APNs token changes, and not to renew. So it asks `info` first, and mints after. When the last such sign-in goes (the switch off, a sign-out, the sign-in removed, its plugin gone, or its admin turning sending off), it stops renewing, and contacts the relay again only when one qualifies again.
- **One App Attest key per install.** The app makes it at its first mint, not before. It keeps its key ID, the sealed attested key, and the attestation's receipt (unused for now; it lets a later relay ask Apple for the fraud metric).
- **One X25519 key pair per subscription,** made when the subscription is created and kept through renewals. The private key (32 bytes, `rawRepresentation`) is a keychain generic-password item with `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`, so a push can open it while the phone is locked, and a restored phone registers again. It is deleted when the subscription is removed.
- **An app that offers blob version 2** keeps, with that private key, what each `register` answered: the version agreed, and the sender's public key when it is 2. It replaces both at every register. An app that offers only version 1 has neither to keep.
- **Handles:** one per sign-in, minted together. Every attest and mint asks for 20 (relay § 6.4), and the app keeps the ones it needs and discards the rest. Renewed at **20 days**, when the APNs token changes, and before any register after `info` said `registered: false`, each only while the first rule above holds. An old handle is never sent to a plugin again.
- **Register** each sign-in after each mint, when its person has new-content notifications on, its server's `info` lists protocol 1 and `enabled: true`, and its `relay`, in normal form (§ 11.1), equals the app's own relay in the same form. § 11.2's table says what the app does with each answer.
- **Remove** when the switch goes off, at sign-out, when the sign-in is removed, and when the sign-in goes dormant. At sign-out, send `DELETE` **before** Jellyfin's `POST /Sessions/Logout`, while the token is still valid. If the `DELETE` fails, the device-row check ends the subscription at the next send.
- **Check `info`** at most once a day per sign-in, when the app already talks to that server. If the plugin has dropped the subscription (`gone`, a lost file, a rotation), mint and register again. An app that offers version 2 also registers again in either of these cases:
  - **`info` shows a version 2 subscription with no `senderPublicKey`, whatever the app holds,** even when it holds no key either. The plugin sends that subscription nothing until the app registers again. Its sender key is lost (§ 12.1), an earlier version of the plugin has written the data file (§ 15), or the server can't seal version 2 now.
  - **The `senderPublicKey` in `info` isn't what the app holds** for that subscription: another key, none where it holds one, or one where it holds none. An answer was lost, or the server's data file was restored from a backup.
- **When a push arrives:**
  1. Read `v` and `blob`. If `v` is not 1, or the blob isn't 481 bytes with a version the app opens (`0x01`, and `0x02` if it offers version 2), there is no hint.
  2. Try each push key whose subscription agreed the blob's version, until one opens the blob. A version 2 blob is opened only with the sender's public key kept beside that push key. **For a version 2 subscription, a version 1 blob opens nothing.** A key that fails costs one X25519 (two in version 2) and one failed tag.
  3. If it opens, the message's titles are a hint for that key's sign-in, unless the message version is unknown or `sealedAt` is more than 24 hours old.
  4. **Always** run the current person's normal check, on all their servers, inside the 30 seconds iOS allows. A push for another profile's sign-in notifies nobody; that person sees the news on Home next time.

## 14. Limits

The relay's limits are relay § 9: the lives of a challenge (120 s), a handle (30 days) and an attested key (365 days), the previous seal secret's 35 days, the request bodies, 100 pairs per push request, `MAX_OPEN`, `SEND_BUDGET`, and blobs of 1 to 3,000 bytes. Finly's own limits:

| Limit | Value | Why |
|---|---|---|
| App renews handles at | 20 days | A third of the handle's 30 days in hand, for a phone that is off for a while |
| Handles per attest or mint | always 20 | One per sign-in; a fixed count hides how many (§§ 1 to 8) |
| Blob size | exactly 481 bytes, in both versions | Inside the relay's 1 to 3,000 bytes |
| Gap between a plugin's push requests | at least 1 s | 10 requests in 10 s at most, half the per-address limit |
| Titles per message | 24, then **many** | |
| Pushes per subscription | 2 per 60 minutes, 20 minutes apart | Apple's "two or three per hour" |
| Re-sends of an `again` pair | 3 | |
| The plugin's wait for an answer | 60 s | The relay answers inside 30 s (relay § 9) |
| Quiet wait | 120 s with no activity, capped at 15 minutes from the first add | § 14.1 |
| Subscription without renewal | 60 days | Twice the handle's life |
| Subscriptions | 25 per user, 10,000 per server | |
| Per-address limit at the relay | 20 requests per 10 s per address on `/apns/*`, blocked for 10 s | § 14.2 |

### 14.1 The quiet wait

120 seconds is a proposal. With metadata from local NFO files, a new item's rating and tags landed within a second or two of its add. With internet metadata it can land later, and that hasn't been measured. Because `ItemUpdated` on a pending item restarts the wait, a slow lookup lengthens the burst rather than racing it.

**How to confirm it:** on a test server with internet metadata on, add a single movie, a single episode, a season of 10 episodes, and a 200-file batch. For each item, log the time of `ItemAdded`, of every `ItemUpdated`, and of the moment its rating and tags are set. Then:

- the quiet wait must exceed the longest gap between two events in one scan (its 99th percentile), and
- the 15-minute cap must exceed the time from the first add to the last rating landing, for the 200-file batch.

Adjust both numbers in the plugin, which owns them. Neither is on the wire.

An item whose rating still hasn't landed when the burst ends is judged as unrated. The worst case is an encrypted hint naming a title its user can't open; the app's own check asks the server as that user, and the server hides it.

### 14.2 Per-address limits at the relay

The relay keeps no counters. Finly's zone has the rate limiting rule relay § 9.1 describes, which acts before the Worker runs: path starts with `/apns/`, counted by address, **20 requests per 10 seconds**, block for 10 seconds.

- A plugin sends its requests one at a time, at least 1 second apart (§ 12.6), so it makes at most 10 requests in any 10 seconds and stays under the limit. A server with many subscriptions needs several requests, so a large burst takes some seconds. If a plugin is blocked anyway, it waits `retryAfter` 60 and counts a re-send.
- An app makes two requests per renewal (a challenge and a mint), so many phones behind one carrier address are fine.
- It doesn't stop a flood from many addresses. Such a flood can spend a daily quota, if the relay's instance has one, and stop pushes until the reset; nothing leaks, and the apps keep polling.

## 15. Versions

The relay's versions are relay § 10: its routes, the seal, each sealed layout, client data, the push request and answer, and the APNs payload's `v`. Finly's:

| Part | Where its version is | Who reads it |
|---|---|---|
| The APNs payload | its `v` field (relay § 8.4) | the app |
| The blob | byte 0, bound by the AAD | the app (and the plugin, which seals it) |
| The message | byte 0 of the plaintext | the app |
| The plugin's routes | the path, `/Finly/v1/…`, listed by `info`'s `protocols` | the plugin, the app |

**How a newer part meets an older one:**

- **The app and the relay**, and **the plugin and the relay**, follow relay § 10. A new app that finds no route version in common with the relay mints nothing and doesn't register: the person keeps polling. A plugin that finds none sends nothing and keeps its subscriptions (§ 12.6), and the app polls.
- **An old app, a newer plugin.** The plugin keeps every route version its `protocols` lists, and keeps sealing every blob version a stored subscription chose. It stops sealing an old blob version only when no subscription uses it. So an app that offers only blob version 1 gets the answers and the blobs it always did.
- **A subscription moves to a newer blob version only at a register,** never by itself. A version 2 subscription is never sent a version 1 blob, even when a version 2 one can't be sealed.
- **An older plugin, a newer plugin's data file.** The sender's private key is an optional field, so the file's own version doesn't change. A plugin that knows only blob version 1 reads the file, ignores the field, sends a version 2 subscription nothing, and drops the field the next time it writes the file. Its `info` lists only version 1 and shows no `senderPublicKey`, so the app registers again (§ 13), with version 1. If the plugin is updated again first, the subscription has no sender key, and the same `info` check repairs it (§ 12.1).
- **A new app, an old plugin.** The app uses the highest version in `protocols` that it speaks, and sends every blob version it can open. If there is none in common (`409 no_common_blob_version`, or no common protocol), it doesn't register.
- **A push answer the plugin doesn't know.** A v1 relay answers only `accepted`, `gone`, `again` and `refused`. A plugin treats any other string as `again` (§ 12.6).
- **An APNs payload or a message the app doesn't know.** No hint, and the app still runs its check: any push is a reason to look.
- **Who refuses, and with what:** the relay as relay § 10 says. The plugin refuses a register with no common blob version (`409`). The app ignores what it can't read. No part ever guesses at a version it doesn't know.

## 16. What each part sees, keeps and logs

### 16.1 The relay

Relay § 11 says what the relay sees, keeps and logs. In short: it keeps nothing, and logs nothing about a token, a handle, a blob or an address. Finly's instance keeps every Cloudflare log, trace and tail off (§ 18). For Finly, that means:

- **It doesn't learn how many sign-ins a phone has.** Every mint from Finly's app asks for 20 handles (§§ 1 to 8), whatever the phone uses.
- **The most sensitive thing it could learn.** At each push, the relay opens the handle and sees the phone's APNs token, in a request from the posting server's address: the connection's source IP, often a home's. If it logged them, it could build a map of which servers each phone uses, and how often each server adds content. The relay is built never to keep or log either, and that promise is the only protection. The relay receives no server ID: the app knows which server a push came from by which of its keys opens the blob.
- **It can't read a blob.** The plugin encrypts each blob to a key only the app holds (§ 9).
- **It doesn't say which sign-ins share a phone** (§§ 1 to 8, and relay § 8.3).

### 16.2 The plugin

- **It stores** § 12.1's fields, and nothing else. The device row ID is Jellyfin's own internal number for the sign-in, the blob version is a format number, and the sender's private key is random: none says anything more about a person.
- **It shows the sender's public key** only to the sign-in whose subscription it belongs to (§ 11), and the private key to nobody.
- **It sends** only push requests, to Finly's relay alone (§ 11.1): handles and blobs. No diagnostics, no analytics, no crash reports, no other address. Its `User-Agent` names the plugin and nothing about the server.
- **The relay learns** from one request how many subscriptions a burst reaches on that server. Apple learns nothing it doesn't already: a background push to a device.

### 16.3 The app

- **It sends the relay** its APNs token and App Attest objects at a mint, always asking for 20 handles, and nothing else. It mints only when a sign-in has new-content notifications on and its server's plugin lists the protocol with sending on (§ 13). Otherwise it sends the relay nothing.
- **It sends the plugin** handles and a public key, over a sign-in it already has. It sends the APNs token nowhere but the relay.

## 17. Test vectors

`vectors/blob.json` holds the blob and the message, as JSON. `gen/` makes it:

```sh
cd gen
npm ci
node make-vectors.ts check    # rebuilds the file in memory, compares byte for byte, exits 1 on any difference
node make-vectors.ts write    # rewrites it
```

It needs Node 24 or later, and `@noble/curves` (2.4.0, pinned). Before it writes or checks anything, it reproduces RFC 9180 § A.2.1 (Base mode) and § A.2.3 (Auth mode), both in this suite: `enc`, the shared secret, the key schedule, and two seals and opens. It also round-trips and refuses every case below.

**Every key and ephemeral key** is the first bytes of SHA-256 of a label written in `gen/make-vectors.ts`. They exist only for these vectors. The clock is 1796151700 throughout, as in the relay's vectors.

| File | What it holds |
|---|---|
| `blob.json` | A recipient key pair, three messages (three titles, **many**, and 24 titles) with each step of HPKE (`enc`, shared secret, key, base nonce, AAD) and the blob and APNs payload. Blob refusals: a changed ciphertext byte, a changed `enc` byte, a changed version byte, a changed tag byte, and the other sign-in's key. Message cases, each in a blob that opens: `count` 25, **many** with titles, kind 0, kind 3, non-zero padding, a count one short of the titles, message version 2, and an unknown flag bit (read). An item ID in dashed form with its right bytes and .NET's wrong ones. Under `version2`: a sender key pair, the first message in a version 2 blob with each step of HPKE, and the refusals: the same four changed bytes, the other sign-in's key, another sender's key, a Base-mode blob that carries version 2, and a version 1 blob relabelled as version 2 |

The CryptoKit and .NET HPKE implementations used to design this protocol each opened all three of `blob.json`'s version 1 blobs to the same messages, and CryptoKit refused the four changed ones. CryptoKit also opens the version 2 blob to its message, and refuses every one of version 2's refusals.

**The relay's vectors** (the seal, the handle, the challenge and client data, the attested key, the provider token, and the push route) are in the library, relay § 12. Its `push.json` carries an opaque 481-byte blob, the size of Finly's v1 blob.

**The real device.** Finly's instance is tested against a run by a real iPhone: a challenge, `attest`, and two `mint`s, under App Attest's development environment. The test replays it through the Worker Finly deploys, and pushes every handle it got through the push route, carrying `blob.json`'s first blob, with Apple stood in for.

## 18. Finly's instance

Finly's instance of the relay is the library at a release tag (`v1.0.0`), pinned to that tag's commit, and deployed with Finly's own settings. Those values are kept private. What a reader of this protocol needs is what each setting is for:

| Setting | What it decides |
|---|---|
| Route and `BASE_PATH` | Where the relay answers. Finly's is `https://getfinly.app/apns`, the one base the plugin posts to (§ 11.1) |
| `APNS_TEAM_ID`, `APNS_KEY_ID`, `APNS_KEY` | The APNs key the relay pushes with, and its team |
| `APP_IDS` | The apps the relay mints and pushes for. Finly's lists Finly's app |
| `ALLOWED_CATEGORIES`, `ALLOW_DEVELOPMENT`, `ALLOW_NO_CATEGORY` | Which App Attest environments and validation categories `attest` accepts |
| `SEND_BUDGET`, `MAX_OPEN` | How many pairs one push request sends and opens (relay § 8.3) |
| `SEAL_KEY_CURRENT`, `SEAL_KEY_PREVIOUS` | The seal secrets (relay § 2), set by the account's owner and never in any repository |
| Logs | Every Cloudflare log, trace, Logpush and tail off (relay § 11) |

Relay § 13 says what each setting means, its default, and how the relay checks them. Until the secrets are set, or if a setting fails its check, every route answers `503 unavailable`.

**A per-address rate limit** on `/apns/` (§ 14.2) acts before the Worker runs.

**Removing Finly's app from `APP_IDS`** ends every subscription for it, on every server, at the first push (relay § 2.2).
