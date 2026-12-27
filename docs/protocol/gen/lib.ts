// Reference code for Finly's part of the push protocol: the blob and the message inside it (PROTOCOL.md § 9
// and § 10). It exists to make and check the test vectors. It is not the plugin or the app, and it takes its
// randomness (ephemeral keys) as arguments so every output is fixed.
//
// Primitives: node:crypto (SHA-256, HMAC-SHA256, ChaCha20-Poly1305) and @noble/curves (X25519).

import { createCipheriv, createDecipheriv, createHash, createHmac } from "node:crypto";
import { x25519 } from "@noble/curves/ed25519.js";

// ---------- bytes ----------

export const utf8 = (s: string): Uint8Array => new TextEncoder().encode(s);
export const hex = (b: Uint8Array): string => Buffer.from(b).toString("hex");
export const unhex = (s: string): Uint8Array => new Uint8Array(Buffer.from(s, "hex"));
export const b64url = (b: Uint8Array): string => Buffer.from(b).toString("base64url");

export function concat(...parts: Uint8Array[]): Uint8Array {
  const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
  let o = 0;
  for (const p of parts) {
    out.set(p, o);
    o += p.length;
  }
  return out;
}

export const u8 = (n: number) => new Uint8Array([n]);
export function u16(n: number): Uint8Array {
  return new Uint8Array([(n >>> 8) & 0xff, n & 0xff]);
}
export function u32(n: number): Uint8Array {
  if (!Number.isInteger(n) || n < 0 || n > 0xffffffff) throw new Error("u32 out of range");
  return new Uint8Array([(n >>> 24) & 0xff, (n >>> 16) & 0xff, (n >>> 8) & 0xff, n & 0xff]);
}
export const readU32 = (b: Uint8Array, o: number) => ((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]) >>> 0;

export const sha256 = (b: Uint8Array): Uint8Array => new Uint8Array(createHash("sha256").update(b).digest());
/** Fixed test bytes: the first n bytes of SHA-256(label). Every test key, IV and nonce comes from a label. */
export const testBytes = (label: string, n = 32): Uint8Array => sha256(utf8(label)).slice(0, n);

// ---------- a layout this code refuses ----------

export class LayoutError extends Error {}

// ---------- HPKE, RFC 9180 Base and Auth modes, DHKEM(X25519, HKDF-SHA256) / HKDF-SHA256 / ChaCha20-Poly1305 (§ 9) ----------

const KEM_ID = 0x0020, KDF_ID = 0x0001, AEAD_ID = 0x0003;
const KEM_SUITE = concat(utf8("KEM"), u16(KEM_ID));
const HPKE_SUITE = concat(utf8("HPKE"), u16(KEM_ID), u16(KDF_ID), u16(AEAD_ID));
const hmac = (key: Uint8Array, data: Uint8Array) => new Uint8Array(createHmac("sha256", key).update(data).digest());

function labeledExtract(suite: Uint8Array, salt: Uint8Array, label: string, ikm: Uint8Array): Uint8Array {
  return hmac(salt.length ? salt : new Uint8Array(32), concat(utf8("HPKE-v1"), suite, utf8(label), ikm));
}
function labeledExpand(suite: Uint8Array, prk: Uint8Array, label: string, info: Uint8Array, len: number): Uint8Array {
  const labeled = concat(u16(len), utf8("HPKE-v1"), suite, utf8(label), info);
  let t = new Uint8Array(0);
  const out: Uint8Array[] = [];
  for (let i = 1, have = 0; have < len; i++) {
    t = hmac(prk, concat(t, labeled, u8(i)));
    out.push(t);
    have += t.length;
  }
  return concat(...out).slice(0, len);
}

export type HpkeContext = { enc: Uint8Array; sharedSecret: Uint8Array; key: Uint8Array; baseNonce: Uint8Array; exporterSecret: Uint8Array };

const MODE_BASE = 0x00, MODE_AUTH = 0x02;

function keySchedule(mode: number, sharedSecret: Uint8Array, info: Uint8Array) {
  const empty = new Uint8Array(0);
  const pskIdHash = labeledExtract(HPKE_SUITE, empty, "psk_id_hash", empty);
  const infoHash = labeledExtract(HPKE_SUITE, empty, "info_hash", info);
  const ctx = concat(u8(mode), pskIdHash, infoHash);
  const secret = labeledExtract(HPKE_SUITE, sharedSecret, "secret", empty);
  return {
    key: labeledExpand(HPKE_SUITE, secret, "key", ctx, 32),
    baseNonce: labeledExpand(HPKE_SUITE, secret, "base_nonce", ctx, 12),
    exporterSecret: labeledExpand(HPKE_SUITE, secret, "exp", ctx, 32),
  };
}

function dh(sk: Uint8Array, pk: Uint8Array): Uint8Array {
  const out = x25519.getSharedSecret(sk, pk);
  if (out.every((x) => x === 0)) throw new Error("X25519 gave all zeros"); // RFC 9180 § 7.1.4
  return out;
}

/** ExtractAndExpand: kem_context is enc || pkR in Base mode, and enc || pkR || pkS in Auth mode. */
function kemSharedSecret(dhOut: Uint8Array, ...kemContext: Uint8Array[]): Uint8Array {
  const eaePrk = labeledExtract(KEM_SUITE, new Uint8Array(0), "eae_prk", dhOut);
  return labeledExpand(KEM_SUITE, eaePrk, "shared_secret", concat(...kemContext), 32);
}

/** SetupBaseS with a given ephemeral private key (RFC 9180's DeriveKeyPair is not needed: skE is given). */
export function setupBaseS(pkR: Uint8Array, info: Uint8Array, skE: Uint8Array): HpkeContext {
  const enc = x25519.getPublicKey(skE);
  const sharedSecret = kemSharedSecret(dh(skE, pkR), enc, pkR);
  return { enc, sharedSecret, ...keySchedule(MODE_BASE, sharedSecret, info) };
}
export function setupBaseR(enc: Uint8Array, skR: Uint8Array, info: Uint8Array): HpkeContext {
  const pkR = x25519.getPublicKey(skR);
  const sharedSecret = kemSharedSecret(dh(skR, enc), enc, pkR);
  return { enc, sharedSecret, ...keySchedule(MODE_BASE, sharedSecret, info) };
}
/** SetupAuthS with a given ephemeral private key: the sender's own key pair is bound into the shared secret. */
export function setupAuthS(pkR: Uint8Array, info: Uint8Array, skS: Uint8Array, skE: Uint8Array): HpkeContext {
  const enc = x25519.getPublicKey(skE);
  const sharedSecret = kemSharedSecret(concat(dh(skE, pkR), dh(skS, pkR)), enc, pkR, x25519.getPublicKey(skS));
  return { enc, sharedSecret, ...keySchedule(MODE_AUTH, sharedSecret, info) };
}
export function setupAuthR(enc: Uint8Array, skR: Uint8Array, info: Uint8Array, pkS: Uint8Array): HpkeContext {
  const sharedSecret = kemSharedSecret(concat(dh(skR, enc), dh(skR, pkS)), enc, x25519.getPublicKey(skR), pkS);
  return { enc, sharedSecret, ...keySchedule(MODE_AUTH, sharedSecret, info) };
}

function nonceFor(base: Uint8Array, seq: number): Uint8Array {
  const n = base.slice();
  for (let i = 0, s = seq; i < 8 && s > 0; i++, s = Math.floor(s / 256)) n[11 - i] ^= s & 0xff;
  return n;
}
export function aeadSeal(ctx: HpkeContext, seq: number, aad: Uint8Array, pt: Uint8Array): Uint8Array {
  const c = createCipheriv("chacha20-poly1305", ctx.key, nonceFor(ctx.baseNonce, seq), { authTagLength: 16 });
  c.setAAD(aad, { plaintextLength: pt.length });
  return new Uint8Array(Buffer.concat([c.update(pt), c.final(), c.getAuthTag()]));
}
export function aeadOpen(ctx: HpkeContext, seq: number, aad: Uint8Array, ct: Uint8Array): Uint8Array {
  if (ct.length < 16) throw new Error("too short");
  const d = createDecipheriv("chacha20-poly1305", ctx.key, nonceFor(ctx.baseNonce, seq), { authTagLength: 16 });
  d.setAAD(aad, { plaintextLength: ct.length - 16 });
  d.setAuthTag(ct.subarray(ct.length - 16));
  return new Uint8Array(Buffer.concat([d.update(ct.subarray(0, ct.length - 16)), d.final()]));
}
export const x25519Public = (sk: Uint8Array) => x25519.getPublicKey(sk);

// ---------- the blob and its message (PROTOCOL.md § 9 and § 10) ----------

export const BLOB_VERSION = 1;
export const BLOB_INFO = utf8("finly/push/v1");
export const BLOB2_VERSION = 2;
export const BLOB2_INFO = utf8("finly/push/v2");
export const MESSAGE_LENGTH = 432;
export const MAX_IDS = 24;
export const KIND = { series: 1, movie: 2 } as const;

export type Message = {
  many: boolean;
  firstAddedAt: number;
  sealedAt: number;
  items: { kind: "series" | "movie"; id: string }[]; // id: Jellyfin's 32-hex-digit form
};

/** What .NET's plain Guid.ToByteArray() gives: its first three fields little-endian. The wrong bytes for a message. */
export function dotnetToByteArray(id: string): Uint8Array {
  const b = idBytes(id);
  return concat(b.slice(0, 4).reverse(), b.slice(4, 6).reverse(), b.slice(6, 8).reverse(), b.slice(8));
}

/** A Jellyfin item ID as 16 bytes: the 32 hex digits of its "N" form, in order (Guid.ToByteArray(bigEndian: true)). */
export function idBytes(id: string): Uint8Array {
  const s = id.replace(/-/g, "").toLowerCase();
  if (!/^[0-9a-f]{32}$/.test(s)) throw new LayoutError("bad item ID");
  return unhex(s);
}

export function packMessage(m: Message): Uint8Array {
  if (m.many && m.items.length) throw new LayoutError("many carries no IDs");
  if (m.items.length > MAX_IDS) throw new LayoutError("too many IDs");
  const body = concat(
    u8(1),
    u8(m.many ? 1 : 0),
    u32(m.firstAddedAt),
    u32(m.sealedAt),
    u8(m.items.length),
    ...m.items.map((i) => concat(u8(KIND[i.kind]), idBytes(i.id))),
  );
  const out = new Uint8Array(MESSAGE_LENGTH);
  out.set(body);
  return out;
}

export function unpackMessage(p: Uint8Array): Message {
  if (p.length !== MESSAGE_LENGTH || p[0] !== 1) throw new LayoutError("bad message");
  const many = (p[1] & 1) === 1;
  const count = p[10];
  if (count > MAX_IDS || (many && count)) throw new LayoutError("bad count");
  const items: Message["items"] = [];
  for (let i = 0; i < count; i++) {
    const o = 11 + i * 17;
    const kind = p[o] === 1 ? "series" : p[o] === 2 ? "movie" : null;
    if (!kind) throw new LayoutError("bad kind");
    items.push({ kind, id: hex(p.subarray(o + 1, o + 17)) });
  }
  if (p.subarray(11 + count * 17).some((x) => x !== 0)) throw new LayoutError("padding not zero");
  return { many, firstAddedAt: readU32(p, 2), sealedAt: readU32(p, 6), items };
}

/** Blob v1: 0x01 | enc (32) | ChaCha20-Poly1305 ciphertext of the 432-byte message, with its tag (448). 481 bytes. */
export function sealBlob(pkR: Uint8Array, message: Uint8Array, skE: Uint8Array) {
  const aad = u8(BLOB_VERSION);
  const ctx = setupBaseS(pkR, BLOB_INFO, skE);
  const ct = aeadSeal(ctx, 0, aad, message);
  return { ctx, aad, blob: concat(aad, ctx.enc, ct) };
}

export function openBlob(skR: Uint8Array, blob: Uint8Array): Uint8Array {
  if (blob.length !== 1 + 32 + MESSAGE_LENGTH + 16 || blob[0] !== BLOB_VERSION) throw new LayoutError("bad blob");
  const ctx = setupBaseR(blob.subarray(1, 33), skR, BLOB_INFO);
  return aeadOpen(ctx, 0, blob.subarray(0, 1), blob.subarray(33));
}

/** Blob v2: v1's layout and size with 0x02 first, sealed in Auth mode with the sender's private key. 481 bytes. */
export function sealBlob2(pkR: Uint8Array, message: Uint8Array, skS: Uint8Array, skE: Uint8Array) {
  const aad = u8(BLOB2_VERSION);
  const ctx = setupAuthS(pkR, BLOB2_INFO, skS, skE);
  return { ctx, aad, blob: concat(aad, ctx.enc, aeadSeal(ctx, 0, aad, message)) };
}

export function openBlob2(skR: Uint8Array, pkS: Uint8Array, blob: Uint8Array): Uint8Array {
  if (blob.length !== 1 + 32 + MESSAGE_LENGTH + 16 || blob[0] !== BLOB2_VERSION) throw new LayoutError("bad blob");
  const ctx = setupAuthR(blob.subarray(1, 33), skR, BLOB2_INFO, pkS);
  return aeadOpen(ctx, 0, blob.subarray(0, 1), blob.subarray(33));
}

// ---------- the APNs payload that carries a blob (the relay's § 8.4) ----------

export const apnsPayload = (blob: Uint8Array) => `{"aps":{"content-available":1},"v":1,"blob":"${b64url(blob)}"}`;
