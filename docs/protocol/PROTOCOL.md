# The push protocol

Version 1. This document is the contract between three parts:

- **The relay** (`blind-relay`): a stateless Cloudflare Worker. It turns an app's APNs token into a sealed **handle**, and forwards encrypted **blobs** to Apple as background pushes. It knows nothing of Jellyfin or Finly. Finly's instance answers at `https://getfinly.app/apns`.
- **The plugin** (`jellyfin-plugin-finly`): a Jellyfin plugin. It keeps one **subscription** per sign-in, watches the library, and sends the relay one batch per burst of new content.
- **The app** (Finly): proves itself to the relay with App Attest, registers each sign-in with its server's plugin, and opens the blob when a push wakes it.

Each part, its layout, its limits, its errors and its version are below. The test vectors in `vectors/` hold the bytes, and `gen/` makes them (§ 17).

## Contents

1. [Conventions](#1-conventions)
2. [The relay seal](#2-the-relay-seal)
3. [The challenge](#3-the-challenge)
4. [The attested key](#4-the-attested-key)
5. [The handle](#5-the-handle)
6. [The relay's routes: challenge, attest, mint](#6-the-relays-routes-challenge-attest-mint)
7. [The APNs provider token](#7-the-apns-provider-token)
8. [The relay's push route](#8-the-relays-push-route)
9. [The blob](#9-the-blob)
10. [The message inside the blob](#10-the-message-inside-the-blob)
11. [The plugin's routes](#11-the-plugins-routes)
12. [The plugin: subscriptions and sending](#12-the-plugin-subscriptions-and-sending)
13. [The app](#13-the-app)
14. [Limits](#14-limits)
15. [Versions](#15-versions)
16. [What each part sees, keeps and logs](#16-what-each-part-sees-keeps-and-logs)
17. [Test vectors](#17-test-vectors)
18. [The relay's configuration](#18-the-relays-configuration)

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

## 1. Conventions

- **Binary in JSON** is base64url ([RFC 4648 § 5](https://www.rfc-editor.org/rfc/rfc4648#section-5)) with no padding. A reader refuses any other alphabet, padding, or a string that doesn't encode back to itself.
- **Integers** in byte layouts are unsigned and big-endian. `u8` is one byte, `u32` four.
- **Times** in byte layouts and in the relay's JSON are Unix seconds. The plugin's JSON uses ISO 8601 UTC strings, as Jellyfin does.
- **Strings** in byte layouts are UTF-8, preceded by a `u8` length (`str8`), 1 to 255 bytes.
- **The relay's clock** is the only clock that judges a challenge, a handle or an attested key. The app never compares the relay's times with its own, beyond scheduling renewals.
- **Hex** appears only in the APNs token inside client data (§ 6.4) and in the test vectors.
- **Unknown JSON fields** are ignored by every reader, so a later version can add one.
- "Refuse" means: answer the error named, and change nothing.

## 2. The relay seal

Every value the relay hands out and later takes back (a challenge, an attested key, a handle) is sealed the same way. Only the relay can open it, and the holder can neither read nor change it.

**The cipher:** AES-256-GCM. A 96-bit random IV per seal, a 128-bit tag.

**The key:** one per relay secret and per purpose:

```
key = HKDF-SHA256(ikm = secret, salt = "blind-relay/seal/v1", info = purpose, length = 32)
purpose ∈ { "challenge", "attested-key", "handle" }
```

A secret is at least 32 random bytes.

**The layout:**

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | seal version, `0x01` |
| 1 | 1 | key ID, 1 to 255 |
| 2 | 12 | IV |
| 14 | n | ciphertext of the purpose's layout (§ 3 to § 5) |
| 14 + n | 16 | GCM tag |

**The AAD:** the UTF-8 of `"blind-relay/seal/v1/" + purpose`, then the two header bytes. So a value sealed for one purpose never opens as another, and a changed version or key ID fails the tag.

**Opening, in order:**

| Check | Refusal |
|---|---|
| At least 30 bytes | `too_short` |
| Byte 0 is `0x01` | `newer_version` when byte 0 is higher than any seal version the relay knows, else `unknown_version` |
| The relay holds a secret for byte 1 | `unknown_key` |
| AES-GCM opens with this purpose's key and AAD | `does_not_open` |
| The plaintext's byte 0 (its layout version) is `0x01` | `newer_version` when higher than any layout version the relay knows, else `bad_layout` |
| The plaintext parses as the purpose's layout, exactly | `bad_layout` |

How each route reports these is in § 6 and § 8. A route never says which check failed beyond its own error code.

**`newer_version` is not the holder's fault.** It means a relay that is older than the one that sealed the value: a rollback, or two versions serving at once. So no route treats it as a dead value: the push route answers `again` (§ 8.3), and `attest` and `mint` answer `503 unavailable` (§ 6.1). Every other refusal is final.

**IVs are random**, so sealing the same value twice gives different bytes. The bound is per key, and each purpose has its own key: at 2³² seals under one purpose's key, the chance of an IV repeating reaches 2⁻³². Only the `challenge` key is driven by callers who haven't proved anything, and a repeated IV there could at worst let someone forge challenges, which only widens the replay window of § 16.1. The `handle` and `attested-key` keys seal only after App Attest. Rotate the secret long before any key nears the bound (§ 2.1).

### 2.1 Rotation

The relay holds a **current** secret and, during a rotation, a **previous** one. Each has its own key ID, chosen by the operator. Key ID 0 is never used. The one exception is the middle step of a two-step rotation (below): the previous secret may carry the current key ID while it is **the same secret**, so the relay still holds just one key.

- The current secret seals and opens. The previous one only opens.
- **To rotate:** the new secret becomes current with a new key ID, and the old current becomes previous.
- **Keep the previous secret for 35 days**: the handle's 30-day life plus 5 days. In that time every app renews its handles (it does so at 20 days, § 13) and so re-registers, and every mint re-seals the app's attested key under the current secret (§ 6.5). Then drop the previous secret.
- **A handle survives a rotation** for as long as the previous secret is held: up to its own expiry when the operator waits the 35 days.
- **An attested key** sealed under a dropped secret answers `attested_key_invalid`, and the app attests a new key. Only an install that hasn't minted for the whole 35 days meets this.
- **An emergency rotation** (a leaked secret) drops the previous secret at once. Every handle then answers `gone`, the plugins delete those subscriptions, and each app registers again at its next daily `info` check (§ 13). Every attested key answers `attested_key_invalid` and is attested again.

The relay never holds more than two secrets.

**The order matters.** Each `wrangler secret put` is its own deployment. If the new current secret lands first, the relay holds only the new key until the previous one lands, and every live handle answers `gone` in that gap. So, either:

1. **in one step:** set both in one deployment, with `wrangler secret bulk`; or
2. **in two steps:** set `SEAL_KEY_PREVIOUS` to a copy of the current setting (the same key ID and the same secret), wait for that deployment, and only then set `SEAL_KEY_CURRENT` to the new secret with a new key ID. Between the two, both settings carry the same key ID and the same secret: that middle state is allowed (§ 18), and the relay serves as before.

Dropping the previous secret after the 35 days is one deployment and needs no order.

### 2.2 Deployments and rollbacks

A deployment that changes the seal secrets, a layout or seal version, or `APP_IDS` goes to every request at once:

- **Never a gradual deployment** (two versions serving at once) for such a change. While it runs, the old version can't open what the new one sealed.
- **Never a rollback** past such a change. An older relay doesn't know a newer seal or layout version.

If either happens anyway, `newer_version` (§ 2) keeps it from deleting anything: the push route answers `again`, and the plugins drop at most a few hints. But a rollback that brings back an older set of secrets, or an `APP_IDS` that drops an app, is not covered: every handle sealed under a secret the relay no longer holds, and every handle for an app it no longer lists, answers `gone` everywhere at the first push. `gone` for an unknown key ID must stay, because the emergency rotation above depends on it. So check `APP_IDS` and the key IDs before every deployment, and roll back only code, never the secrets.

The relay also checks its own configuration before it serves anything (§ 18), so a malformed setting answers `503 unavailable`, which every client treats as "try later", not `gone`.

## 3. The challenge

A challenge is a sealed, short-lived nonce. It proves that an attestation or assertion was made for this relay, recently.

**Layout v1** (purpose `challenge`), 21 bytes:

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | layout version, `0x01` |
| 1 | 4 | `expiresAt`, u32: the relay's clock plus 120 seconds |
| 5 | 16 | random nonce |

Sealed, it is 51 bytes, and the **challenge string** is its base64url: 68 characters.

- **Life:** 120 seconds. Past `expiresAt`, it is refused as `challenge_expired`.
- **Not single-use.** The relay keeps no list of used challenges. A request replayed inside the 120 seconds is accepted again (§ 16.1 says what that costs).
- A challenge is used inside client data (§ 6.4), never on its own.

## 4. The attested key

App Attest's public key, which the app keeps sealed and sends back with each mint. The relay keeps nothing.

**Layout v1** (purpose `attested-key`):

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | layout version, `0x01` |
| 1 | 4 | `expiresAt`, u32 |
| 5 | 1 | App Attest environment: `0` development, `1` production |
| 6 | 1 | validation category (§ 6.3), or `0` when the attestation carried none |
| 7 | 1 + n | app ID, `str8`: `TEAMID.bundle.id` |
| 8 + n | 65 | the key's public point, P-256 uncompressed (`0x04 ‖ X ‖ Y`) |

For a 35-byte app ID it seals to 138 bytes (184 characters).

- **Life:** 365 days, and **every mint re-seals it** with a new expiry under the current secret. A key that keeps minting never expires, so the app rarely makes a new App Attest key, as Apple asks.
- **One per install**, not one per sign-in. The relay knows no accounts, so the install is App Attest's "user". More keys would cost more calls to Apple and raise Apple's count of keys per device, for nothing.
- The key ID App Attest uses is `SHA-256(public point)`, so it isn't stored.

## 5. The handle

A handle names one device's APNs token without showing it. The plugin holds it; only the relay can open it.

**Layout v1** (purpose `handle`):

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | layout version, `0x01` |
| 1 | 4 | `expiresAt`, u32: the relay's clock plus 30 days |
| 5 | 1 | APNs environment: `0` development (sandbox), `1` production |
| 6 | 1 + n | app ID, `str8`: `TEAMID.bundle.id` |
| 7 + n | 1 + t | APNs token, a `u8` length (1 to 255) then the bytes (32 today) |

The seal's own header (§ 2) carries the seal version and the key ID. For a 35-byte app ID and a 32-byte token, a handle is 105 bytes, or 140 characters.

- **Life:** 30 days. The app renews at 20 (§ 13).
- **Every mint seals a fresh IV**, so two handles for the same token never match. The app gives each sign-in its own handle, so no two servers hold the same handle.
- **What makes the relay refuse a handle at push** (§ 8.3): not base64url, a seal refusal (§ 2), a bad layout, past `expiresAt`, or an app ID no longer listed. Each answers `gone`, except `newer_version`, which answers `again`.

## 6. The relay's routes: challenge, attest, mint

### 6.1 What every route shares

- **The base** is the relay's mount. For Finly's instance, `https://getfinly.app/apns`. Routes are `<base>/v1/<name>`.
- **Method:** `POST` only, `Content-Type: application/json`. Anything else is `405 method_not_allowed`.
- **Errors** are JSON: `{"error": "<code>"}`, with `"step"` added for `attestation_invalid` and `assertion_invalid` (the check that failed), and `"supported": [1]` for `unknown_version`. An error never echoes a value from the request.
- **An unknown version** in the path (`<base>/v9/mint`) answers `404 unknown_version`, listing the versions the relay serves. Any other unknown path is `404 not_found`.

| Status | Code | Meaning |
|---|---|---|
| 400 | `bad_request` | Not JSON, a field missing or of the wrong type, client data that breaks § 6.4 |
| 401 | `challenge_invalid` | The challenge doesn't open |
| 401 | `challenge_expired` | Past its 120 seconds |
| 401 | `attestation_invalid` | One of § 6.3's checks failed (`step` names it) |
| 401 | `assertion_invalid` | One of § 6.5's checks failed |
| 401 | `attested_key_invalid` | The attested key doesn't open: its secret was dropped, or it was changed |
| 401 | `attested_key_expired` | Past its 365 days |
| 403 | `app_not_allowed` | The app ID isn't listed, or the environment or signing kind isn't allowed |
| 404 | `unknown_version`, `not_found` | |
| 405 | `method_not_allowed` | |
| 413 | `too_large`, `too_many_pairs` | Over § 14's limits |
| 500 | `internal` | |
| 503 | `unavailable` | The relay can't serve: a secret is missing, its configuration is invalid (§ 18), or a challenge or attested key has a seal or layout version newer than it knows (§ 2) |

**What the app does.** On `attest`, the attestation is made over one client data string, so it can't be reused with a new challenge. And as Apple documents App Attest, a key that has been attested can't be attested again, and an `attestKey` error other than `serverUnavailable` means a new key (to confirm on a device when the app is built). **So on `attest`, every answer but `200` ends that key**, with one exception: while the challenge has time left, the app may send **the same body** again after no answer, a `5xx` or Cloudflare's `429` or 1027. The relay is stateless, so that works, and a `503` for a newer challenge may reach the newer version next time. Once the challenge has run out, the next try makes a new key.

| Answer | On `attest` | On `mint` |
|---|---|---|
| No answer (a network failure, a timeout) | Send the same body again, while the challenge has time left; then a new key at the next try | Send the same body again, while the challenge has time left |
| `500`, `503`, Cloudflare's `429` or 1027 | The same | Keep the attested key. After a `503`, try once more at once with a new challenge and assertion (it may reach a newer version); otherwise try at the next renewal |
| `challenge_invalid`, `challenge_expired` | Make a new App Attest key, then a new challenge and `attest`, once | A new challenge and a new assertion, once |
| `attestation_invalid` | A new key at the next renewal | n/a |
| `assertion_invalid` | n/a | Attest a new key, once |
| `attested_key_invalid`, `attested_key_expired` | n/a | Attest a new key |
| `app_not_allowed` | Stop asking until the app updates; then a new key | Stop asking until the app updates |
| `bad_request`, `404`, `405`, `413` | A new key at the next renewal: it's a bug. A `404 unknown_version` falls back to a version the relay lists (§ 15) | Keep the attested key; nothing until the next renewal. A `404 unknown_version` falls back the same way |

Cloudflare answers on the relay's behalf in two cases: `429` from the per-address rule (§ 14), and error 1027 when the daily request quota is spent on Workers Free (the route fails closed). The plugin treats both as `again` for every pair (§ 12.6).

### 6.2 `challenge`

```
POST <base>/v1/challenge
(an empty body, or {})

200 {"challenge": "<68 characters>", "expiresAt": 1796151820}
```

It answers anyone. It costs a request from the daily quota and nothing else (§ 14).

- **The body** is at most 4 KB (`413 too_large`). A body that isn't empty must be a JSON object, else `400 bad_request`.
- **An empty body still sends `Content-Type: application/json`** (§ 6.1). Without it, the answer is `405 method_not_allowed`.

### 6.3 `attest`: a new App Attest key, and its first handles

The app makes an App Attest key, gets a challenge, builds client data (§ 6.4), and calls `attestKey(keyId, clientDataHash: SHA-256(clientData))`.

```
POST <base>/v1/attest
{"keyId": "<base64url, 32 bytes>", "attestation": "<base64url>", "clientData": "<the exact string the app hashed>"}

200 {
  "attestedKey": "<base64url>", "attestedKeyExpiresAt": 1827687700,
  "handles": ["<base64url>", "…"], "handleExpiresAt": 1798743700,
  "attestEnvironment": "production", "validationCategory": 4
}
```

`validationCategory` is `null` when the attestation carries none. The app keeps `attestedKey`, its key ID and the attestation's receipt (§ 13).

**The key ID has two encodings.** App Attest's `generateKey()` returns the key ID as standard base64 with padding, and `attestKey` and `generateAssertion` take that same string. The relay's `keyId` field is base64url with no padding (§ 1). So the app re-encodes the same 32 bytes for the relay, and keeps App Attest's own string for its App Attest calls. `vectors/attested-key.json` gives both.

**The relay's checks, in order:**

1. The body is at most 16 KB, and the three fields are strings.
2. Client data parses and passes § 6.4. Its challenge opens and is in date.
3. **The attestation**, as Apple's [Validating apps that connect to your server](https://developer.apple.com/documentation/devicecheck/validating-apps-that-connect-to-your-server) says, with `clientDataHash = SHA-256(UTF-8 of clientData)`:
   1. `x5c` holds exactly two certificates. The intermediate is signed by Apple's App Attestation Root CA, which the relay pins in its code and never takes from a request. The leaf is signed by the intermediate. Names chain, both are in date at the relay's clock, the intermediate is a CA, and the leaf's key is P-256. A critical extension the relay doesn't know, in either certificate, refuses it ([RFC 5280 § 4.2](https://www.rfc-editor.org/rfc/rfc5280#section-4.2)).
   2. `nonce = SHA-256(authData ‖ clientDataHash)` equals the leaf's extension `1.2.840.113635.100.8.2`, read strictly as `30 24 a1 22 04 20 ‖ nonce`.
   3. `SHA-256(leaf public point)` equals `keyId`.
   4. `rpIdHash` equals `SHA-256` of a listed app ID. The relay tries each, so the request doesn't name its app.
   5. The counter is 0.
   6. The AAGUID is `appattestdevelop` (development) or `appattest` followed by seven `0x00` bytes (production). Development is refused unless allowed (§ 18).
   7. The credential ID equals `keyId`, and the COSE key in `authData` equals the leaf's key.
   8. The validation category, from the extensions map after the COSE key when present, is allowed (§ 18). Apple's values: `2` TestFlight, `3` development signing, `4` App Store, `5` enterprise or ad hoc; `0` and `7` to `9` are invalid. The map may follow the key without the extension-data flag set: read whatever follows the key as one CBOR item. The map's key is the text string `apple_validation_category_01`, and its value is a byte string of 4 bytes, the category as a little-endian `u32`. A map without that key counts as no category (`0`), which `ALLOW_NO_CATEGORY` governs, as does no map at all. A map that isn't one CBOR map, a value that isn't 4 bytes, or a category outside 1 to 255 or one of Apple's invalid values fails this step.
4. The relay seals the attested key (§ 4) and `handles` handles (§ 5) from client data's token and environment.

A failed check in step 3 answers `401 attestation_invalid` with `step` set to one of `x5c`, `nonce`, `keyId`, `rpIdHash`, `counter`, `aaguid`, `credentialId`, `coseKey`, `category`. An unlisted app or a refused environment or category is `403 app_not_allowed`. So an `rpIdHash` that matches no listed app is `403 app_not_allowed`, and step `rpIdHash` means only that `authData` is too short to hold one.

### 6.4 Client data

The app signs client data with App Attest, so the token and environment inside it can't be changed or swapped. It is a JSON object, sent as a string, and the relay hashes **the exact string it receives**: it never re-serialises it. It parses the string only to read its fields. (The order of the checks differs by route: `attest` reads client data first, to open its challenge, § 6.3; `mint` verifies the assertion first, § 6.5.)

```json
{"v":1,"challenge":"<the challenge string>","apnsToken":"<lowercase hex>","apnsEnvironment":"production","handles":20}
```

| Field | Rule |
|---|---|
| `v` | The number `1`. Any other value is `400 bad_request` |
| `challenge` | A challenge string from this relay, in date |
| `apnsToken` | Lowercase hex, 2 to 510 characters, even |
| `apnsEnvironment` | `"development"` (sandbox) or `"production"`: the app's own `aps-environment` |
| `handles` | An integer, 1 to 20: how many handles to seal for this token |

At most 2 KB. A string that breaks a rule is `400 bad_request`. The App Attest environment (§ 6.3, step 3.6) and the APNs environment are independent: a TestFlight build attests in production and pushes in production, and a development build may use either for App Attest.

**The app always asks for 20 handles**, the most a mint seals, and keeps only the ones it needs. So the relay never learns how many sign-ins on a phone have notifications on. The cost is an answer of about 2.8 KB and twenty AES seals. The relay accepts any count from 1 to 20, for other clients; Finly's app never sends another. A phone with more than 20 such sign-ins mints twice.

`vectors/challenge.json` gives client data that passes and each kind that is refused.

### 6.5 `mint`: new handles, with an attested key

```
POST <base>/v1/mint
{"attestedKey": "<base64url>", "assertion": "<base64url>", "clientData": "<the exact string the app hashed>"}

200 {
  "handles": ["<base64url>", "…"], "handleExpiresAt": 1798743700,
  "attestedKey": "<base64url, re-sealed>", "attestedKeyExpiresAt": 1827687700
}
```

The app builds client data with a fresh challenge and calls `generateAssertion(keyId, clientDataHash: SHA-256(clientData))`. It replaces its stored attested key with the one in the answer.

**The relay's checks, in order:**

1. The body is at most 4 KB, and the three fields are strings.
2. The attested key opens (else `401 attested_key_invalid`, or `503 unavailable` for `newer_version`) and is in date (else `401 attested_key_expired`). Its app ID is still listed, and its environment and category are still allowed (else `403 app_not_allowed`). `vectors/attested-key.json` gives each case.
3. **The assertion** (CBOR `{signature, authenticatorData}`):
   1. `nonce = SHA-256(authenticatorData ‖ SHA-256(UTF-8 of clientData))`.
   2. `signature` is DER ECDSA P-256 with SHA-256 over `nonce` (so `nonce` is hashed once more inside ECDSA), under the attested key's point.
   3. `rpIdHash`, the first 32 bytes of `authenticatorData`, equals `SHA-256(app ID)`.
   4. `authenticatorData` is at least 37 bytes; anything after the 37-byte header (Apple's extensions map) is allowed. The AT flag may be set with no credential.
   5. The counter (bytes 33 to 36) is read and **never compared**: there is nowhere to keep the last one.
   
   A failure is `401 assertion_invalid` with `step` set to `signature`, `rpIdHash` or `authenticatorData`.
4. Client data parses and passes § 6.4, and its challenge opens and is in date.
5. The relay seals the handles, and re-seals the attested key with `expiresAt` = now + 365 days under the current secret.

## 7. The APNs provider token

The relay signs Apple's provider token so that every isolate, everywhere, sends **the same bytes** for 20 minutes. Apple refuses a third distinct token on one HTTP/2 connection (`429 TooManyProviderTokenUpdates`) and then refuses everything on that connection, and the relay can't see or choose its connections.

- **Header:** exactly `{"alg":"ES256","kid":"<key ID>"}`, no spaces.
- **Claims:** exactly `{"iss":"<team ID>","iat":<iat>}`, no spaces, in that order.
- **`iat`** = `floor(now / 1200) × 1200`: the start of the current 20-minute window. The token is 0 to 20 minutes old, inside Apple's hour, and changes no more than once every 20 minutes.
- **Signature:** ECDSA P-256 with SHA-256 over `base64url(header) "." base64url(claims)`, with the nonce from [RFC 6979](https://www.rfc-editor.org/rfc/rfc6979) (deterministic), then **normalised to low S**: when `s > n/2`, the relay sends `n − s`. As the raw 64-byte `r ‖ s`.
- **Token:** `base64url(header) "." base64url(claims) "." base64url(signature)`.

**Why low S.** ES256 ([RFC 7518 § 3.4](https://www.rfc-editor.org/rfc/rfc7518#section-3.4)) doesn't ask for it, and Apple has almost certainly accepted high-S tokens: tokens signed with WebCrypto, which doesn't normalise, were accepted in testing. But it isn't proven, and a refusal would fail about half of all 20-minute windows. A low-S signature is valid ECDSA for every verifier, and normalising keeps the token deterministic, so nothing is lost. The relay is the only signer, so matching an un-normalised signer buys nothing.

`vectors/jwt.json` checks the signer's nonce against RFC 6979 § A.2.5 first (whose `s` is high, so run it before normalising), then gives a test key, a clock, the token, and a window whose raw signature is high-S, with the token the relay sends for it.

## 8. The relay's push route

### 8.1 The request

```
POST <base>/v1/push
{"pairs": [{"handle": "<base64url>", "blob": "<base64url>"}, …]}
```

Anyone may call it. A handle is the only authority it needs.

The request's own checks, in order, before any pair is opened:

1. A body over **512 KB**: `413 too_large`, before it is parsed.
2. Not JSON, no `pairs` array, or `pairs` empty: `400 bad_request`.
3. More than **100 pairs**: `413 too_many_pairs`.
4. A pair that isn't an object with a string `handle` and a string `blob`: `400 bad_request`.

100 pairs of v1 blobs make about 80 KB. 100 pairs of 3,000-byte blobs make about 420 KB, so the body cap leaves room for a later blob version. `vectors/push.json` gives each refusal.

### 8.2 The answer

```
200 {"answers": ["accepted", "gone", "again", "refused", …], "retryAfter": 60}
```

`answers` has one entry per pair, in the request's order. A v1 relay answers only these four strings.

| Answer | Means | The plugin |
|---|---|---|
| `accepted` | Apple took the push | Done |
| `gone` | The handle won't open, has expired, names an app no longer listed, or Apple says the token is dead | Deletes the subscription |
| `again` | Not sent this time: the pair fell outside what the relay sends or opens in one request, its handle came from a newer relay (`newer_version`), or Apple or the network failed in a way that isn't the subscription's fault | Sends that pair again after `retryAfter` (§ 12.6) |
| `refused` | The blob can't be sent: not base64url, empty, over 3,000 bytes, or Apple refused the payload | Drops that blob and keeps the subscription |

`retryAfter` is in seconds, the largest that applies to any `again`: `0` for a pair past the send window or past `MAX_OPEN` (§ 8.3), `60` for `newer_version` and after a transient failure, `1200` after Apple's `429 TooManyRequests`. With no `again`, it is `0`.

**Why a fourth answer.** A blob Apple refuses for its payload would be refused every time, so `again` would loop forever, and `gone` would delete a good subscription for a plugin's bug. The relay also checks the blob before it sends (base64url, 1 to 3,000 bytes), so Apple should never see a payload it refuses. `refused` covers both.

### 8.3 What the relay does, in order

1. **Pairs past `MAX_OPEN`** (§ 18; by position, from 0) answer `again` and are never opened. A Worker can't measure its own CPU time, so a fixed count is how the relay stays inside its CPU limit. The default, 100, opens every pair.
2. **Each other pair, in order:**
   1. Open the handle (§ 5). `newer_version`: `again`. Any other refusal: `gone`. Either way nothing is sent. (The seal version byte is read before the tag, so a client could forge a handle that answers `again` forever. Only the sign-in that registered it can put it in a plugin, and it costs only that server's own sends until 60 days without renewal: § 12.2.)
   2. Check the blob: strict base64url, 1 to 3,000 bytes. Otherwise `refused`, and nothing is sent.
3. **The send window** is the first `SEND_BUDGET` pairs (§ 18) that passed step 2, **by position**. Every pair that passed step 2 after the window answers `again`, duplicates included.
4. **Dedupe inside the window.** The key is the handle's (APNs environment, app ID, token). The first pair in the window with a key stands for it, and every later pair in the window with that key gets the same answer. A duplicate's own blob is never sent.
5. **Send** one push per distinct key in the window, in order of first appearance.
6. **Map Apple's answers:**

| Apple | Answer |
|---|---|
| `200` | `accepted` |
| `410` (any reason: `Unregistered`, `ExpiredToken`) | `gone` |
| `400 BadDeviceToken`, `DeviceTokenNotForTopic`, `MissingDeviceToken` | `gone`: the token is dead or belongs to another app or environment. Apple answers a wrong environment exactly like a bad token |
| `413 PayloadTooLarge`, `400 PayloadEmpty` | `refused` |
| `429 TooManyRequests` | `again`, `retryAfter` 1200 |
| any other `400`, `403` (the provider token), `404`, `405`, `429 TooManyProviderTokenUpdates`, `500`, `503`, a network error, a refused stream, the subrequest cap | `again`, `retryAfter` 60 |

7. **Answer**, and forget the request.

**Why the window is by position.** A pair's answer then depends only on its own position, its own handle and blob, and, inside the window, on the pair that stood for its key. So no answer says which pairs past the window share a device. Had the relay counted distinct keys instead, a duplicate past the budget would answer `accepted` while every new key answered `again`, and a plugin could learn which of its sign-ins share a phone. The cost: a device whose duplicate falls past the window gets a second push when the plugin sends that pair again. That is within Apple's two or three an hour.

**What it can't hide.** Inside the window, a duplicate takes its first pair's answer, so Apple's answers for one token reach every subscription on that phone together: a `410` when the app is deleted, a `429 TooManyRequests`, a `BadDeviceToken`. A plugin that watched for subscriptions that always fail together, and are deleted in the same batch, could guess over time that they share a phone. That needs rare events, and mostly comes once the phone is gone. The only remedy would be to send every duplicate's blob, which undoes dedupe. So the promise is only this: the relay's answers never say which sign-ins share a phone (§ 16.1).

If a request runs past the CPU limit anyway, Cloudflare ends it (error 1102). The plugin counts that as `again` for every pair, which is safe.

`410` arrives slowly. Apple accepted pushes to a deleted app's token for at least 12 minutes after the uninstall, so a dead subscription costs a few wasted pushes before it is `gone`. The handle's expiry and the plugin's 60 days are the backstops.

Apple closes a connection after about 33 error answers in a row (`GOAWAY`), refusing the streams still in flight. Those are `again`, and safe to send again.

### 8.4 What the relay sends to Apple

For each push:

```
POST https://api.push.apple.com/3/device/<token, lowercase hex>        (production)
POST https://api.sandbox.push.apple.com/3/device/<token, lowercase hex> (development)
authorization: bearer <the provider token, § 7>
apns-push-type: background
apns-priority: 5
apns-topic: <the app ID's bundle part: everything after the first ".">
apns-expiration: <now + 3600>
content-type: application/json

{"aps":{"content-available":1},"v":1,"blob":"<the blob, base64url>"}
```

The body is exactly that, with no spaces. `v` is the payload's version (§ 15). A 3,000-byte blob makes a 4,047-byte payload, inside Apple's 4,096. A v1 blob (481 bytes) makes 689. There is no `apns-collapse-id` and no `apns-id`.

Apple doesn't dedupe: the same token twice in one request woke the app twice. The relay's dedupe (step 4) is needed.

## 9. The blob

The blob is what the plugin encrypts to one subscription's public key. The relay and Apple carry it and can't read it. The relay never looks inside it; this section is between the plugin and the app.

**HPKE** ([RFC 9180](https://www.rfc-editor.org/rfc/rfc9180)), Base mode, single-shot:

| | |
|---|---|
| KEM | DHKEM(X25519, HKDF-SHA256), `0x0020` |
| KDF | HKDF-SHA256, `0x0001` |
| AEAD | ChaCha20-Poly1305, `0x0003` |
| `info` | the UTF-8 of `finly/push/v1` |
| AAD | the blob's version byte, `0x01` |

Why this suite: CryptoKit names it (`HPKE.Ciphersuite.Curve25519_SHA256_ChachaPoly`); its keys and `enc` are 32 bytes; and ChaCha20-Poly1305 is constant time in software, where BouncyCastle's AES isn't hardware-backed on ARM servers (Raspberry Pis, ARM NAS boxes).

**Blob v1**, exactly 481 bytes (642 characters):

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | blob version, `0x01`. It fixes the suite, `info` and AAD, so no suite IDs go in the clear |
| 1 | 32 | `enc`: the sender's ephemeral X25519 public key |
| 33 | 448 | ciphertext of the 432-byte message (§ 10), with its 16-byte tag |

- **Each blob is one `Seal`** with a new ephemeral key. A blob is never reused for another subscription.
- **No key hint in the clear.** The app tries each of its push keys (§ 13). A hint would save a few X25519 operations and let the relay and Apple link pushes by key.
- **Every v1 blob is the same size**, so its size says nothing about how much changed.
- **The plugin's sender** is RFC 9180 Base mode built on BouncyCastle's X25519, HKDF and ChaCha20-Poly1305 (BouncyCastle's C# library has no HPKE). It is checked against RFC 9180's official vectors, sender side included, and against `vectors/blob.json`. The plugin only seals; opening exists in its tests.
- **The app** opens with CryptoKit's `HPKE.Recipient`.

A blob that fails to open is refused, whatever the reason: a changed byte anywhere, a wrong key, or an unknown version.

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
  "version": "1.1.0",
  "protocols": [1],
  "enabled": true,
  "relay": "https://getfinly.app/apns",
  "blobVersions": [1],
  "subscription": {"registered": true, "blobVersion": 1, "expiresAt": "2027-01-30T19:01:40Z"}
}
```

`subscription` is `{"registered": false}` when this sign-in has none, including when the stored subscription belongs to an earlier device row with the same `DeviceId` (§ 12.2).

- **This route is never versioned**, so any app can ask any plugin. Later versions only add fields.
- `protocols`: the route versions this plugin serves (`/Finly/v<N>/…`).
- `enabled`: `false` when the server's admin has turned sending off. The app then doesn't register.
- `relay`: the relay base the plugin posts to, in **normal form**: `https`, the scheme and host in lowercase, no default port, no trailing slash, no query or fragment. **The plugin's relay is fixed at Finly's relay**, `https://getfinly.app/apns`, and `relay` reports it: no setting changes it, and the admin page shows it as information only. A handle opens only at the relay that sealed it, so a fixed relay is the only one that could send anything. **The app still registers only when this equals, in the same normal form, the relay it mints from**, so a later plugin or app that names another relay never registers a handle it can't use.
- A server without the plugin answers `404`. The app then polls, as before.

### 11.2 `register`: create or renew this sign-in's subscription

```
PUT /Finly/v1/Subscription
{"handle": "<base64url>", "publicKey": "<base64url, 32 bytes>", "blobVersions": [1]}

200 {"registered": true, "blobVersion": 1, "expiresAt": "2027-01-30T19:01:40Z"}
```

- `blobVersions`: the blob versions the app can open with this key. The plugin picks the highest it also seals, and stores it.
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
| 503 | `disabled` | The admin has turned sending off | Tries again at the next daily `info` |
| 503 | `full` | The server holds 10,000 subscriptions | Tries again at the next daily `info` |
| other, or no answer | | | Tries again at the next daily `info` |

### 11.3 `remove`

```
DELETE /Finly/v1/Subscription

204
```

Removes this sign-in's subscription. It answers `204` when there was none, too. If it fails, the device-row check (§ 12.2) ends the subscription once the sign-in ends.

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
| created | when it was first registered |
| renewed | when it was last registered |

Never a private key, and never an APNs token: the plugin can't read one. Everything else (pending items, send times, re-sends) lives in memory and goes with a restart, which at worst costs one push too many or one too few.

Removing the plugin removes its data file.

### 12.2 When a subscription goes

1. The app removes it (§ 11.3): the switch turned off, a sign-out, the sign-in removed from the app.
2. **The sign-in is gone from the server.** Before every send, the plugin asks Jellyfin for the device row: `IDeviceManager.GetDevices(new DeviceQuery { UserId, DeviceId })`, and keeps only a row whose `Id` is the stored device row ID. No such row, no subscription. Signing in again on the same `DeviceId` makes a new row with a new `Id`, so it doesn't revive a subscription that a revocation ended: only that new sign-in's own `PUT` does. Every way a sign-in ends deletes its row: a sign-out, an admin deleting the device, a password change or set, a user deleted or disabled. Events (`SessionEnded`, `UserDeleted`, `UserPasswordChanged`, `UserUpdated`) may start the same check early, but the row is the truth: events miss a revocation made while no session is live (after any restart), and `SessionEnded` names every user on the `DeviceId`. This relies on Jellyfin keeping a row's `Id` across upgrades. If a database migration ever renumbered the rows, every subscription on that server would fail the check at its next send and be deleted, and each app would register again at its next daily `info` check: a day of missed hints, failing safe. The plugin's checks against each Jellyfin version confirm that `Id`s survive an upgrade.
3. The relay answers `gone`.
4. **60 days without renewal**, checked before every send and once a day.
5. The user is deleted.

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
3. Send each subscription whose pending titles aren't empty and whose pacing allows it (§ 12.5).

### 12.5 Pacing

A subscription gets **at most 2 pushes in any 60 minutes, at least 20 minutes apart.** Apple's guidance for background pushes is "no more than two or three per hour". A subscription that is held keeps its pending titles, and later bursts add to them, until its next slot. At that slot the device row is checked again.

### 12.6 Sending a batch

1. For each subscription to send: build its message (§ 10) from its pending titles, in the order they were first added. `firstAddedAt` is the earliest add among them, `sealedAt` is now. Seal it (§ 9) to the subscription's key.
2. Put the pairs in requests of up to 100 pairs and at most 512 KB of body, and send the requests **one at a time**, to Finly's relay only (§ 11.1). Pairs waiting to be sent again go first in the next request, in their order. The plugin never posts to an address a client supplied, and never follows a redirect. Timeout: 60 seconds.
3. **Pace the requests:** start each at least 1 second after the previous one ended, and wait at least 1 second where `retryAfter` is 0. That keeps a plugin under the relay's per-address limit (§ 14.2).
4. For each answer:
   - `accepted`: clear the subscription's pending titles, and count the push for pacing.
   - `gone`: delete the subscription.
   - `refused`: drop the blob, clear the pending titles, keep the subscription. Keeping the titles would rebuild the same refused blob at every slot; the app's own check finds the content anyway.
   - `again`: send the pair again after `retryAfter` seconds, with the others that came back `again`. At most 3 re-sends per pair. After the third, drop the blob but **keep the pending titles** for the subscription's next slot, without counting a push for pacing: the relay was busy, not wrong. A re-send doesn't count against pacing.
   - Any other string: `again`.
5. **The request as a whole:**
   - An `answers` array whose length isn't the request's number of pairs, or an answer that isn't JSON: `again` for every pair, with `retryAfter` 60.
   - No connection, a timeout, a 5xx (including Cloudflare's error 1102 when a request runs out of CPU), Cloudflare's 429 or 1027: `again` for every pair, with `retryAfter` 60.
   - `404 unknown_version` or `404 not_found`: the relay doesn't serve this route version. Send nothing, drop the batch, keep every subscription, and keep the pending titles. Check the relay's versions again before the next batch (§ 15).
   - `400`, `405` or `413`: the plugin's bug. Drop the batch and keep the subscriptions.

A dropped blob loses only a hint. The app's own background refresh still finds the content.

**Every callback the plugin registers catches everything** (event handlers, timers, hosted services), in a method that names no Jellyfin member. An exception that escapes on a timer or event thread stops the whole Jellyfin server.

## 13. The app

- **The app contacts the relay only when a sign-in needs a handle.** It calls `challenge`, `attest` or `mint` only when at least one sign-in on the device has new-content notifications on **and** its server's `info` (§ 11.1) lists protocol 1 **and** says `enabled: true`. A server whose admin has turned sending off counts for nothing. Otherwise it sends the relay nothing: not at launch, not at sign-in, not when the APNs token changes, and not to renew. So it asks `info` first, and mints after. When the last such sign-in goes (the switch off, a sign-out, the sign-in removed, its plugin gone, or its admin turning sending off), it stops renewing, and contacts the relay again only when one qualifies again.
- **One App Attest key per install.** The app makes it at its first mint, not before. It keeps its key ID, the sealed attested key, and the attestation's receipt (unused for now; it lets a later relay ask Apple for the fraud metric).
- **One X25519 key pair per subscription,** made when the subscription is created and kept through renewals. The private key (32 bytes, `rawRepresentation`) is a keychain generic-password item with `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`, so a push can open it while the phone is locked, and a restored phone registers again. It is deleted when the subscription is removed.
- **Handles:** one per sign-in, minted together. Every attest and mint asks for 20 (§ 6.4), and the app keeps the ones it needs and discards the rest. Renewed at **20 days**, when the APNs token changes, and before any register after `info` said `registered: false`, each only while the first rule above holds. An old handle is never sent to a plugin again.
- **Register** each sign-in after each mint, when its person has new-content notifications on, its server's `info` lists protocol 1 and `enabled: true`, and its `relay`, in normal form (§ 11.1), equals the app's own relay in the same form. § 11.2's table says what the app does with each answer.
- **Remove** when the switch goes off, at sign-out, and when the sign-in is removed. At sign-out, send `DELETE` **before** Jellyfin's `POST /Sessions/Logout`, while the token is still valid. If the `DELETE` fails, the device-row check ends the subscription at the next send.
- **Check `info`** at most once a day per sign-in, when the app already talks to that server. If the plugin has dropped the subscription (`gone`, a lost file, a rotation), mint and register again.
- **When a push arrives:**
  1. Read `v` and `blob`. If `v` is not 1, or the blob isn't 481 bytes with version `0x01`, there is no hint.
  2. Try each push key until one opens the blob. A key that fails costs one X25519 and one failed tag.
  3. If it opens, the message's titles are a hint for that key's sign-in, unless the message version is unknown or `sealedAt` is more than 24 hours old.
  4. **Always** run the current person's normal check, on all their servers, inside the 30 seconds iOS allows. A push for another profile's sign-in notifies nobody; that person sees the news on Home next time.

## 14. Limits

| Limit | Value | Why |
|---|---|---|
| Challenge life | 120 s | Long enough for a slow phone; short enough that a replay is cheap |
| Handle life | 30 days | A stolen handle wakes one device, with pushes it ignores, until then |
| App renews handles at | 20 days | A third of the life in hand, for a phone that is off for a while |
| Attested key life | 365 days, renewed at every mint | Rare new keys, as Apple asks |
| Previous seal secret held | 35 days after a rotation | The handle life plus 5 days |
| Handles per attest or mint | 1 to 20; Finly's app always asks for 20 | One per sign-in; a fixed count hides how many |
| Client data | 2 KB | |
| Request bodies | `challenge` 4 KB, `attest` 16 KB, `mint` 4 KB, `push` 512 KB | An attestation is about 6 KB, about 4 KB of it the receipt. 100 pairs of 3,000-byte blobs are about 420 KB |
| Pairs per push request | 100 | About 80 KB of JSON with v1 blobs |
| Pairs opened per push request (`MAX_OPEN`) | 100 (configurable) | The CPU to open 100 handles likely fits Workers Free's 10 ms; to measure when the relay is built, and lower if it doesn't |
| Send window per push request (`SEND_BUDGET`) | 48 on Workers Free (configurable) | 50 subrequests per invocation on Free, less two spare. Up to 10,000 on Paid |
| Gap between a plugin's push requests | at least 1 s | 10 requests in 10 s at most, half the per-address limit |
| Blob size | 1 to 3,000 bytes at the relay; exactly 481 in v1 | 3,000 bytes keep the APNs payload under 4,096 |
| Titles per message | 24, then **many** | |
| Pushes per subscription | 2 per 60 minutes, 20 minutes apart | Apple's "two or three per hour" |
| Re-sends of an `again` pair | 3 | |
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

The relay keeps no counters. Cloudflare's WAF rate limiting rule for the zone does it before the Worker runs, so a blocked request doesn't count toward the Worker's daily quota: path starts with `/apns/`, counted by address, **20 requests per 10 seconds**, block for 10 seconds. On the Free plan, 10 seconds is the only period and the only block time.

- A plugin sends its requests one at a time, at least 1 second apart (§ 12.6), so it makes at most 10 requests in any 10 seconds and stays under the limit. A server with 1,000 subscriptions on Workers Free needs at least 21 requests (48 sends each), so a burst takes about 21 seconds or more. If a plugin is blocked anyway, it waits `retryAfter` 60 and counts a re-send.
- An app makes two requests per renewal (a challenge and a mint), so many phones behind one carrier address are fine.
- It doesn't stop a flood from many addresses. Such a flood can spend the daily quota on Workers Free and stop pushes for everyone until the reset; nothing leaks, and the apps keep polling. Workers Paid has no daily cap.

## 15. Versions

| Part | Where its version is | Who reads it |
|---|---|---|
| The relay's routes | the path, `<base>/v1/…` | the relay |
| The seal | byte 0 of every sealed value | the relay |
| Each sealed layout (challenge, attested key, handle) | byte 0 of its plaintext | the relay |
| Client data | its `v` field | the relay |
| The push request and answer | the route's version | the relay, the plugin |
| The APNs payload | its `v` field | the app |
| The blob | byte 0, bound by the AAD | the app (and the plugin, which seals it) |
| The message | byte 0 of the plaintext | the app |
| The plugin's routes | the path, `/Finly/v1/…`, listed by `info`'s `protocols` | the plugin, the app |
| The provider token | Apple's format | Apple |

**How a newer part meets an older one:**

- **An old app, a newer relay.** The relay keeps serving every route version that a supported app release still uses. It reads every seal and layout version it ever wrote for at least one handle life (30 days) after it stops writing it, and attested keys for their full 365 days, or until the apps re-attest.
- **A newer sealed value, an older relay** (a rollback, or two versions serving at once). A seal or layout version byte higher than the relay knows is `newer_version` (§ 2): `again` at push, `503 unavailable` at `attest` and `mint`. Nothing is deleted, and the deployment rules of § 2.2 keep it from happening.
- **A new app, an old relay.** The app calls its newest route version. A `404 unknown_version` lists what the relay serves, and the app uses the newest it also speaks. If none, it doesn't register: the person keeps polling.
- **An old app, a newer plugin.** The plugin keeps every route version its `protocols` lists, and keeps sealing every blob version a stored subscription chose. It stops sealing an old blob version only when no subscription uses it.
- **A new app, an old plugin.** The app uses the highest version in `protocols` that it speaks, and sends every blob version it can open. If there is none in common (`409 no_common_blob_version`, or no common protocol), it doesn't register.
- **A newer plugin, an old relay.** The plugin uses the relay's newest route version it speaks. A relay version it doesn't speak is a `404`: it sends nothing and keeps its subscriptions (§ 12.6), and the app polls.
- **A push answer the plugin doesn't know.** A v1 relay answers only `accepted`, `gone`, `again` and `refused`. A plugin treats any other string as `again` (§ 12.6).
- **An APNs payload or a message the app doesn't know.** No hint, and the app still runs its check: any push is a reason to look.
- **Who refuses, and with what:** the relay refuses an unknown route with `404 unknown_version`, unknown client data with `400 bad_request`, an unknown sealed value as that value's refusal (`challenge_invalid`, `attested_key_invalid`, or `gone` for a handle), and a newer one with `503 unavailable` or `again`. The plugin refuses a register with no common blob version (`409`). The app ignores what it can't read. No part ever guesses at a version it doesn't know.

## 16. What each part sees, keeps and logs

### 16.1 The relay

- **It sees:** at a mint, the APNs token, the App Attest objects, and the caller's address; at a push, each handle's contents once opened (the token, the app ID, the environment), the encrypted blobs, the number of pairs, and the caller's address. Cloudflare adds the address in `cf-connecting-ip`, `x-real-ip` and `cf-ipcountry`.
- **It doesn't learn how many sign-ins a phone has.** Every mint from Finly's app asks for 20 handles (§ 6.4), whatever the phone uses.
- **The most sensitive thing it could learn.** At each push, the relay opens the handle and sees the phone's APNs token, in a request from the posting server's address: the connection's source IP, often a home's. If it logged them, it could build a map of which servers each phone uses, and how often each server adds content. The relay is built never to keep or log either, and that promise is the only protection. The relay receives no server ID: the app knows which server a push came from by which of its keys opens the blob. Oblivious HTTP ([RFC 9458](https://www.rfc-editor.org/rfc/rfc9458)), with a separate relay in front, is a possible later step that would hide the server's address from this relay. It is named here as a possibility, not a promise.
- **It keeps nothing.** No storage of any kind: no KV, D1, Durable Objects, R2, Cache API or Analytics Engine binding. Every value it needs later, it seals and hands back.
- **It logs nothing** about a token, a handle, a blob or an address. It writes nothing per request to the console. An error answers a code and never echoes the request. Its Wrangler file turns Cloudflare's logs off: `observability.enabled: false` with `logs.enabled: false`, `logs.invocation_logs: false`, `traces.enabled: false` and `issues.enabled: false`; `logpush: false`; no `tail_consumers` and no `streaming_tail_consumers`; `workers_dev: false`, `preview_urls: false`. A live tail (`wrangler tail`) by someone with access to the account can still watch requests while it runs; nothing is stored.
- **What Cloudflare keeps.** Cloudflare's analytics keep a sample of the requests to the relay's path for up to 31 days, with each request's address, path and user agent, and Security Events record each request the rate limit blocks. Neither holds a request's body, so neither holds a token, a handle or a blob.
- **It doesn't say which sign-ins share a phone.** The relay's answers never say which sign-ins share a phone (§ 8.3). Failures that come together for every subscription on one phone, such as a `410` once the app is deleted, could let a plugin guess it over time.
- **Its route fails closed** at the daily limit, so a request is never passed through to another Worker on the same hostname.
- **What it can't prevent:**
  - A request replayed inside a challenge's 120 seconds gets a second handle for the same device. The signature covers the token, so it can't name another device: the worst case is a wasted push.
  - A device whose OS has been modified can sign for any token it names. App Attest's fraud metric would hint at it, and a stateless relay doesn't fetch it. The worst case is the same.
  - A stolen handle wakes one device until it expires, with pushes the app can't open and ignores.

### 16.2 The plugin

- **It stores** § 12.1's fields, and nothing else. The device row ID is Jellyfin's own internal number for the sign-in, and the blob version is a format number: neither says anything more about a person.
- **It sends** only push requests, to Finly's relay alone (§ 11.1): handles and blobs. No diagnostics, no analytics, no crash reports, no other address. Its `User-Agent` names the plugin and nothing about the server.
- **The relay learns** from one request how many subscriptions a burst reaches on that server. Apple learns nothing it doesn't already: a background push to a device.

### 16.3 The app

- **It sends the relay** its APNs token and App Attest objects at a mint, always asking for 20 handles, and nothing else. It mints only when a sign-in has new-content notifications on and its server's plugin lists the protocol with sending on (§ 13). Otherwise it sends the relay nothing.
- **It sends the plugin** handles and a public key, over a sign-in it already has. It sends the APNs token nowhere but the relay.

## 17. Test vectors

`vectors/` holds every byte layout and every crypto step, as JSON. `gen/` makes them:

```sh
cd gen
npm ci
node make-vectors.ts check    # rebuilds every file in memory, compares byte for byte, exits 1 on any difference
node make-vectors.ts write    # rewrites them
```

It needs Node 24 or later, and `@noble/curves` and `@noble/hashes` (2.4.0, pinned). Before it writes or checks anything, it reproduces RFC 6979 § A.2.5 (P-256, SHA-256, "sample") and RFC 9180 § A.2.1 (Base mode, this suite: `enc`, the shared secret, the key schedule, and two seals and opens), and it round-trips and refuses every case below.

**Every key, secret, IV, nonce and ephemeral key** is the first bytes of SHA-256 of a label written in `gen/make-vectors.ts`. They exist only for these vectors. The app ID is made up (`ABCDE12345.com.example.pushapp`). The relay's clock is 1796151700 throughout.

| File | What it holds |
|---|---|
| `seal.json` | The two test secrets (key IDs 1 and 2), the AES key each derives for each purpose, and one seal with its AAD. § 18's check on the two seal settings through a rotation: before, the two-step middle state (a copy under the same key ID), after, and the refusals (the same key ID with another secret, key ID 0, a short secret, no current secret) |
| `handle.json` | A handle's fields, layout and sealed bytes, under the current and the previous key. Each case gives its refusal and its push answer. Refusals: expired, a key ID the relay doesn't hold, the right key ID with the wrong secret, a changed ciphertext bit, a changed key-ID byte, a newer seal version (`again`), seal version 0, a newer layout version (`again`), layout version 0, an environment byte of 2, a token length of 0, a trailing byte, a challenge offered as a handle, too short, not base64url, an app no longer listed, and the previous key's handle after the rotation |
| `challenge.json` | A challenge's nonce, layout and string, the clock at which it is refused, and client data with its `clientDataHash`. Client data cases: valid ones, then `v` 2 or a string, uppercase, odd-length or empty hex, `handles` 0, 21, 2.5 or a string, an unknown environment, over 2 KB, not JSON, an array, a handle as the challenge, a challenge that isn't base64url, an expired challenge, a newer challenge layout and seal version (`503`), and seal version 0 |
| `attested-key.json` | An attested key's fields, layout and seal, its key ID in both encodings, and its re-seal at a later mint. Cases under a stated policy: App Store, TestFlight and no category accepted; expired, an unlisted app, development signing, enterprise, App Attest's development environment, a dropped key ID, a changed byte, seal version 0, and a newer layout or seal version (`503`) refused. The P-256 point stands in for an App Attest key |
| `jwt.json` | RFC 6979's own check, a test APNs key (`.p8`, scalar and public key), the window's `iat`, the token, the next window's token, and a window whose raw signature is high-S, with its raw and normalised tokens |
| `blob.json` | A recipient key pair, three messages (three titles, **many**, and 24 titles) with each step of HPKE (`enc`, shared secret, key, base nonce, AAD) and the blob and APNs payload. Blob refusals: a changed ciphertext byte, a changed `enc` byte, a changed version byte, a changed tag byte, and the other sign-in's key. Message cases, each in a blob that opens: `count` 25, **many** with titles, kind 0, kind 3, non-zero padding, a count one short of the titles, message version 2, and an unknown flag bit (read). An item ID in dashed form with its right bytes and .NET's wrong ones |
| `push.json` | Three push requests, each with its `SEND_BUDGET` and `MAX_OPEN`, Apple's stub answers, the requests the relay must make to Apple (URL, headers, body), and the answer. **A mixed batch** (window 5): a duplicate inside the window, an expired handle, an oversize, empty, standard-base64 and padded blob, the previous key, Apple's `410` and `503`, pairs past the window, a duplicate of a sent device past the window (`again`), a changed handle, a key ID the relay doesn't hold, an unlisted app, and a newer seal and layout version (`again`). **Apple's answers:** one pair per row of § 8.3's table, then a duplicate inside the window whose first pair Apple answered `again`. **The window and `MAX_OPEN`:** an expired handle past the window (`gone`) and past `MAX_OPEN` (`again`), and `retryAfter` 0. Then the request's own refusals: not JSON, no or empty `pairs`, a non-string or missing field, 101 pairs, and a body over 512 KB |

The CryptoKit and .NET HPKE implementations used to design this protocol each opened all three of `blob.json`'s blobs to the same messages, and CryptoKit refused the four changed ones.

**What isn't here:** App Attest attestations and assertions can't be made without a device and Apple. The relay's tests use Apple's public sample attestation, public assertion fixtures, and a fixture made on a real iPhone against a relay challenge.

## 18. The relay's configuration

| Setting | Kind | What it is |
|---|---|---|
| `APP_IDS` | variable | The app IDs it mints and pushes for, `TEAMID.bundle.id`, comma-separated |
| `SEAL_KEY_CURRENT` | secret | `<key ID>:<base64 secret>`, at least 32 random bytes |
| `SEAL_KEY_PREVIOUS` | secret, optional | The same, during a rotation (§ 2.1) |
| `APNS_KEY` | secret | The APNs `.p8` (PKCS#8), its base64 body. Line breaks and other white space are ignored, so a wrapped body works |
| `APNS_KEY_ID`, `APNS_TEAM_ID` | variables | The key's ID, and the team it belongs to. Each is 10 characters, uppercase letters and digits |
| `ALLOW_DEVELOPMENT` | variable | `true` accepts App Attest's development environment and validation category 3. Default `false`. Off for a store build's instance once its development is done |
| `ALLOWED_CATEGORIES` | variable | Validation categories accepted, comma-separated: each an integer from 1 to 255, never `0` or `7` to `9`. Default `2,4` (TestFlight, App Store), plus `3` with `ALLOW_DEVELOPMENT`. `5` (enterprise, ad hoc) is never in Finly's |
| `ALLOW_NO_CATEGORY` | variable | `true` accepts an attestation with no validation category (older iOS versions; § 6.3, step 3.8). Default `true` |
| `SEND_BUDGET` | variable | The send window: pairs sent per request (§ 8.3). Default 48 (Workers Free). Raise it on Paid |
| `MAX_OPEN` | variable | Pairs opened per request (§ 8.3). Default 100. Lower it if 100 doesn't fit the CPU limit |
| `BASE_PATH` | variable | The mount: `/` and a segment, repeated, with no trailing slash. Unset, the relay serves at the root. Finly's is `/apns` |

**How the settings read:**

- **A flag** (`ALLOW_DEVELOPMENT`, `ALLOW_NO_CATEGORY`) is exactly `true` or `false`. Any other value fails the check below.
- **A count** (`SEND_BUDGET`, `MAX_OPEN`) is a positive integer, written without a sign or leading zeros.
- **A variable is read as text.** A Wrangler `vars` entry written as a JSON number or boolean (`48`, `true`) reads as its text (`"48"`, `"true"`), the same as the string.
- **`ALLOWED_CATEGORIES` and `ALLOW_DEVELOPMENT` are independent.** Listing `3` accepts category 3 on its own, with `ALLOW_DEVELOPMENT` off. `ALLOW_DEVELOPMENT` governs two things: App Attest's development environment (the AAGUID, § 6.3 step 3.6), which nothing else accepts, and category 3, which it adds to the list.
- **A request outside `BASE_PATH`** answers `404 not_found` (§ 6.1). At `push`, that is never read as `gone`: the plugin keeps its subscriptions (§ 12.6).

Only the account's owner sets the secrets. Whoever can deploy the relay holds the APNs key and the seal secrets.

**The relay checks its configuration** before it serves any request. If any check fails, every route answers `503 unavailable` and nothing is sealed, opened or sent, so a bad setting never makes a handle answer `gone`:

- `SEAL_KEY_CURRENT` is present, and each seal key has a key ID from 1 to 255 and a secret of at least 32 bytes.
- `SEAL_KEY_PREVIOUS`, when present, has a key ID different from the current one, or the same key ID **and** the same secret (the middle step of a two-step rotation, § 2.1). The same key ID with a different secret is refused: the relay couldn't tell which secret opens a value.
- `APP_IDS` isn't empty, and each entry is `PREFIX.bundle.id` whose prefix is `APNS_TEAM_ID`. An APNs key pushes only to its own team's apps: Apple would answer every push for another team's app `TopicDisallowed`, which is `again` forever. An app whose App ID prefix isn't its Team ID (an old app's legacy prefix) is therefore not supported by this relay: App Attest's `rpIdHash` uses the prefix, and the relay has no way to know which team a legacy prefix belongs to.
- `APNS_KEY` parses as a P-256 key, `APNS_KEY_ID` and `APNS_TEAM_ID` have their form, and `SEND_BUDGET` and `MAX_OPEN` are positive integers.
- Each flag is `true` or `false`, `ALLOWED_CATEGORIES` has its form, and `BASE_PATH` has its form.

Removing an app from `APP_IDS` ends every subscription for it, on every server, at the first push (§ 2.2).
