// Makes the test vectors for Finly's part of the push protocol (the blob and its message), or checks that the
// files in ../vectors are exactly what it makes. The relay's own vectors are in the blind-apns-relay library.
//
//   node make-vectors.ts write   # writes ../vectors/*.json
//   node make-vectors.ts check   # rebuilds them in memory and compares byte for byte; exits 1 on any difference
//
// Every key and ephemeral key here is derived from a label with SHA-256 ("testBytes").
// They are made for these vectors and are never used anywhere else.

import { readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import * as L from "./lib.ts";

const { b64url, hex, unhex, testBytes, utf8 } = L;
const here = import.meta.dirname;
const out = join(here, "..", "vectors");
let failures = 0;
function must(cond: unknown, what: string) {
  if (!cond) {
    failures++;
    console.error(`FAIL ${what}`);
  }
}

const NOW = 1796151700; // 2026-12-01T19:01:40Z. The clock for every vector, as in the relay's.

const vectors: Record<string, unknown> = {};

// ---------- blob.json ----------

{
  // RFC 9180 § A.2.1 (Base mode, the same suite): our HPKE must reproduce it before it makes our vectors.
  const a = JSON.parse(readFileSync(join(here, "rfc9180-a2-1.json"), "utf8"));
  const ctx = L.setupBaseS(unhex(a.pkRm), unhex(a.info), unhex(a.skEm));
  must(hex(ctx.enc) === a.enc && hex(ctx.sharedSecret) === a.shared_secret, "RFC 9180 A.2.1 enc and shared_secret");
  must(hex(ctx.key) === a.key && hex(ctx.baseNonce) === a.base_nonce && hex(ctx.exporterSecret) === a.exporter_secret, "RFC 9180 A.2.1 key schedule");
  a.encryptions.forEach((e: { aad: string; ct: string; pt: string }, seq: number) => {
    must(hex(L.aeadSeal(ctx, seq, unhex(e.aad), unhex(e.pt))) === e.ct, `RFC 9180 A.2.1 seal seq ${seq}`);
    must(hex(L.aeadOpen(L.setupBaseR(unhex(a.enc), unhex(a.skRm), unhex(a.info)), seq, unhex(e.aad), unhex(e.ct))) === e.pt, `RFC 9180 A.2.1 open seq ${seq}`);
  });

  const skR = testBytes("finly test vectors: push key, sign-in 1");
  const pkR = L.x25519Public(skR);
  const otherSkR = testBytes("finly test vectors: push key, sign-in 2");
  const cases: Record<string, unknown>[] = [];
  const messages: { name: string; m: L.Message; ephemeral: string }[] = [
    {
      name: "three titles",
      ephemeral: "finly test vectors: ephemeral key 1",
      m: {
        many: false, firstAddedAt: NOW - 300, sealedAt: NOW,
        items: [
          { kind: "series", id: "0123456789abcdef0123456789abcdef" },
          { kind: "series", id: "fedcba9876543210fedcba9876543210" },
          { kind: "movie", id: "a1b2c3d4e5f60718293a4b5c6d7e8f90" },
        ],
      },
    },
    { name: "many", ephemeral: "finly test vectors: ephemeral key 2", m: { many: true, firstAddedAt: NOW - 900, sealedAt: NOW, items: [] } },
    {
      name: "24 titles, the most a message lists",
      ephemeral: "finly test vectors: ephemeral key 3",
      m: { many: false, firstAddedAt: NOW - 120, sealedAt: NOW, items: Array.from({ length: 24 }, (_, i) => ({ kind: i % 2 ? "movie" : "series", id: hex(testBytes(`finly test vectors: item ${i}`, 16)) })) },
    },
  ];
  for (const { name, m, ephemeral } of messages) {
    const message = L.packMessage(m);
    const skE = testBytes(ephemeral);
    const { ctx: c, aad, blob } = L.sealBlob(pkR, message, skE);
    const back = L.unpackMessage(L.openBlob(skR, blob));
    must(JSON.stringify(back) === JSON.stringify({ ...m, items: m.items.map((i) => ({ kind: i.kind, id: i.id })) }), `blob '${name}' round trip`);
    must((() => { try { L.openBlob(otherSkR, blob); return false; } catch { return true; } })(), `blob '${name}' refused under another key`);
    const payload = L.apnsPayload(blob);
    cases.push({
      name,
      message: { many: m.many, firstAddedAt: m.firstAddedAt, sealedAt: m.sealedAt, items: m.items },
      messageHex: hex(message),
      ephemeralPrivateKeyHex: hex(skE),
      encHex: hex(c.enc),
      sharedSecretHex: hex(c.sharedSecret),
      keyHex: hex(c.key),
      baseNonceHex: hex(c.baseNonce),
      aadHex: hex(aad),
      blobHex: hex(blob),
      blobB64url: b64url(blob),
      blobBytes: blob.length,
      apnsPayload: payload,
      apnsPayloadBytes: utf8(payload).length,
    });
  }
  const first = unhex((cases[0] as { blobHex: string }).blobHex);
  const refusals: Record<string, unknown>[] = [];
  for (const [name, at] of [["a ciphertext byte changed", 100], ["an enc byte changed", 5], ["the version byte changed", 0], ["the tag's last byte changed", first.length - 1]] as const) {
    const b = first.slice();
    b[at] ^= 0x01;
    let refused = false;
    try { L.openBlob(skR, b); } catch { refused = true; }
    must(refused, `blob refused: ${name}`);
    refusals.push({ name, byte: at, blobB64url: b64url(b), expect: "refused" });
  }
  refusals.push({ name: "the other sign-in's key", privateKeyHex: hex(otherSkR), blobB64url: b64url(first), expect: "refused" });
  must(L.packMessage(messages[2].m).length === L.MESSAGE_LENGTH, "a full message fits");

  // Messages a reader refuses (§ 10), each inside a properly sealed blob: the blob opens, the message is no hint.
  const good = L.packMessage(messages[0].m);
  const edit = (f: (m: Uint8Array) => void) => { const m = good.slice(); f(m); return m; };
  const messageCases: Record<string, unknown>[] = [];
  const badMessages: [string, Uint8Array, string, string][] = [
    ["count 25", edit((m) => { m[10] = 25; }), "refused", "Byte 10 is 25: over 24."],
    ["many, with titles", edit((m) => { m[1] = 1; }), "refused", "Flags bit 0 set, count 3."],
    ["kind 0", edit((m) => { m[11] = 0; }), "refused", "The first title's kind is 0."],
    ["kind 3", edit((m) => { m[11] = 3; }), "refused", "The first title's kind is 3: a new kind needs a new message version."],
    ["non-zero padding", edit((m) => { m[431] = 1; }), "refused", "The last byte is 1."],
    ["count one short of the titles", edit((m) => { m[10] = 2; }), "refused", "Count 2, but a third title follows: its bytes are non-zero padding."],
    ["message version 2", edit((m) => { m[0] = 2; }), "refused", "An unknown message version: no hint."],
    ["an unknown flag bit", edit((m) => { m[1] = 2; }), "reads", "Flags bit 1 set: readers ignore it, and the three titles read as usual."],
  ];
  for (const [i, [name, message, expect, note]] of badMessages.entries()) {
    const { blob } = L.sealBlob(pkR, message, testBytes(`finly test vectors: message case ${i}`));
    const opened = L.openBlob(skR, blob);
    must(hex(opened) === hex(message), `message case '${name}' opens`);
    let got = "reads";
    try { L.unpackMessage(opened); } catch { got = "refused"; }
    must(got === expect, `message case '${name}': want ${expect}, got ${got}`);
    messageCases.push({ name, messageHex: hex(message), ephemeralPrivateKeyHex: hex(testBytes(`finly test vectors: message case ${i}`)), blobB64url: b64url(blob), expect, note });
  }

  // The GUID trap (§ 10): an ID in its dashed form, its right bytes, and what .NET's plain ToByteArray() gives.
  const dashed = "0f8fad5b-d9cb-469f-a165-70867728950e";
  const right = L.idBytes(dashed), wrong = L.dotnetToByteArray(dashed);
  must(hex(right) === "0f8fad5bd9cb469fa16570867728950e" && hex(wrong) === "5bad8f0fcbd99f46a16570867728950e", "GUID bytes");
  vectors["blob.json"] = {
    about: "The blob (PROTOCOL.md § 9) and its message (§ 10). HPKE Base mode, DHKEM(X25519, HKDF-SHA256), HKDF-SHA256, ChaCha20-Poly1305; info 'finly/push/v1'; AAD the version byte.",
    suite: { kem: "0x0020", kdf: "0x0001", aead: "0x0003" },
    infoHex: hex(L.BLOB_INFO),
    recipient: { privateKeyHex: hex(skR), publicKeyHex: hex(pkR), publicKeyB64url: b64url(pkR) },
    cases,
    refusals,
    messageCases: {
      about: "Each blob opens with `recipient`'s key. `refused` means the message inside is refused: no hint, and the app still runs its check.",
      cases: messageCases,
    },
    itemId: {
      about: "A Jellyfin item ID in its dashed form. The message carries rightHex: the 32 hex digits in order, Guid.ToByteArray(bigEndian: true) in .NET. wrongHex is what the plain ToByteArray() gives, little-endian in its first three fields: never send it.",
      dashed,
      nForm: dashed.replace(/-/g, ""),
      rightHex: hex(right),
      wrongHex: hex(wrong),
    },
    rfc9180: "gen/rfc9180-a2-1.json (RFC 9180 § A.2.1) is reproduced before these are made: enc, shared_secret, key, base_nonce, exporter_secret, and seq 0 and 1.",
  };
}

// ---------- write or check ----------

const mode = process.argv[2];
if (failures) {
  console.error(`${failures} self-check(s) failed: nothing written`);
  process.exit(1);
}
let differ = 0;
for (const [file, v] of Object.entries(vectors)) {
  const text = JSON.stringify(v, null, 2) + "\n";
  const path = join(out, file);
  if (mode === "write") {
    writeFileSync(path, text);
    console.log(`wrote vectors/${file} (${text.length} bytes, sha256 ${hex(L.sha256(utf8(text))).slice(0, 16)})`);
  } else if (mode === "check") {
    let old = "";
    try { old = readFileSync(path, "utf8"); } catch {}
    const same = old === text;
    if (!same) differ++;
    console.log(`${same ? "same" : "DIFFERS"} vectors/${file} (sha256 ${hex(L.sha256(utf8(text))).slice(0, 16)})`);
  } else {
    console.error("usage: node make-vectors.ts write|check");
    process.exit(2);
  }
}
console.log("self-checks: RFC 9180 A.2.1, and every round trip and refusal passed");
if (differ) process.exit(1);