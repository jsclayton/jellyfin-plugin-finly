// Reference code for the push protocol's byte layouts and crypto steps (PROTOCOL.md).
// It exists to make and check the test vectors. It is not the relay, the plugin or the app,
// and it takes its randomness (IVs, nonces, ephemeral keys) as arguments so every output is fixed.
//
// Primitives: WebCrypto (AES-256-GCM, HKDF, ECDSA verify), node:crypto (HMAC-SHA256, ChaCha20-Poly1305),
// @noble/curves (X25519, and RFC 6979 deterministic ECDSA on P-256).

import { createCipheriv, createDecipheriv, createHash, createHmac } from "node:crypto";
import { x25519 } from "@noble/curves/ed25519.js";
import { p256 } from "@noble/curves/nist.js";

const subtle = globalThis.crypto.subtle;

// ---------- bytes ----------

export const utf8 = (s: string): Uint8Array => new TextEncoder().encode(s);
export const hex = (b: Uint8Array): string => Buffer.from(b).toString("hex");
export const unhex = (s: string): Uint8Array => new Uint8Array(Buffer.from(s, "hex"));
export const b64url = (b: Uint8Array): string => Buffer.from(b).toString("base64url");
export const b64 = (b: Uint8Array): string => Buffer.from(b).toString("base64");

/** Strict base64url: the alphabet only, no padding, and the bytes must encode back to the same string. */
export function unb64url(s: string): Uint8Array {
  if (!/^[A-Za-z0-9_-]*$/.test(s)) throw new Error("not base64url");
  const b = new Uint8Array(Buffer.from(s, "base64url"));
  if (b64url(b) !== s) throw new Error("not canonical base64url");
  return b;
}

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

// ---------- the relay seal (PROTOCOL.md § 2) ----------

export type Purpose = "challenge" | "attested-key" | "handle";
export const SEAL_VERSION = 1;
const SEAL_LABEL = "blind-relay/seal/v1";

export class SealError extends Error {
  code: "too_short" | "unknown_version" | "newer_version" | "unknown_key" | "does_not_open";
  constructor(code: SealError["code"]) {
    super(code);
    this.code = code;
  }
}

/** The AES-256 key for one secret and one purpose: HKDF-SHA256(secret, salt "blind-relay/seal/v1", info purpose). */
export async function sealKeyBytes(secret: Uint8Array, purpose: Purpose): Promise<Uint8Array> {
  const ikm = await subtle.importKey("raw", secret, "HKDF", false, ["deriveBits"]);
  const bits = await subtle.deriveBits({ name: "HKDF", hash: "SHA-256", salt: utf8(SEAL_LABEL), info: utf8(purpose) }, ikm, 256);
  return new Uint8Array(bits);
}

export const sealAad = (purpose: Purpose, header: Uint8Array) => concat(utf8(`${SEAL_LABEL}/${purpose}`), header);

/** version (1) | key ID (1) | IV (12) | AES-256-GCM(plaintext) | tag (16). */
export async function seal(secret: Uint8Array, keyId: number, purpose: Purpose, plaintext: Uint8Array, iv: Uint8Array): Promise<Uint8Array> {
  if (keyId < 1 || keyId > 255) throw new Error("key ID is 1 to 255");
  if (iv.length !== 12) throw new Error("IV is 12 bytes");
  const header = new Uint8Array([SEAL_VERSION, keyId]);
  const key = await subtle.importKey("raw", await sealKeyBytes(secret, purpose), "AES-GCM", false, ["encrypt"]);
  const ct = new Uint8Array(await subtle.encrypt({ name: "AES-GCM", iv, additionalData: sealAad(purpose, header) }, key, plaintext));
  return concat(header, iv, ct);
}

/** The relay's secrets by key ID: the current one and, during a rotation, the previous one. */
export type Keyring = Map<number, Uint8Array>;

export async function open(ring: Keyring, purpose: Purpose, sealed: Uint8Array): Promise<{ keyId: number; plaintext: Uint8Array }> {
  if (sealed.length < 2 + 12 + 16) throw new SealError("too_short");
  // A version byte higher than any this relay knows is `newer_version` (a rollback, or a newer deployment
  // beside this one): the push route answers `again`, not `gone`. Any other unknown byte is `unknown_version`.
  if (sealed[0] > SEAL_VERSION) throw new SealError("newer_version");
  if (sealed[0] !== SEAL_VERSION) throw new SealError("unknown_version");
  const keyId = sealed[1];
  const secret = ring.get(keyId);
  if (!secret) throw new SealError("unknown_key");
  const key = await subtle.importKey("raw", await sealKeyBytes(secret, purpose), "AES-GCM", false, ["decrypt"]);
  try {
    const pt = await subtle.decrypt(
      { name: "AES-GCM", iv: sealed.subarray(2, 14), additionalData: sealAad(purpose, sealed.subarray(0, 2)) },
      key,
      sealed.subarray(14),
    );
    return { keyId, plaintext: new Uint8Array(pt) };
  } catch {
    throw new SealError("does_not_open");
  }
}

/** A second, independent opener (node:crypto rather than WebCrypto), used only to cross-check the vectors. */
export async function openWithNode(secret: Uint8Array, purpose: Purpose, sealed: Uint8Array): Promise<Uint8Array> {
  const key = await sealKeyBytes(secret, purpose);
  const d = createDecipheriv("aes-256-gcm", key, sealed.subarray(2, 14));
  d.setAAD(sealAad(purpose, sealed.subarray(0, 2)));
  d.setAuthTag(sealed.subarray(sealed.length - 16));
  return new Uint8Array(Buffer.concat([d.update(sealed.subarray(14, sealed.length - 16)), d.final()]));
}

// ---------- sealed payloads (PROTOCOL.md § 3 to § 5) ----------

export class LayoutError extends Error {
  /** True when the layout's version byte is higher than any this code knows (`newer_version`), not a bad layout. */
  newer: boolean;
  constructor(message: string, newer = false) {
    super(message);
    this.newer = newer;
  }
}
export const LAYOUT_VERSION = 1;
/** Byte 0 of a sealed plaintext: 1 is read; higher is `newer_version`; anything else is `bad_layout`. */
function layoutVersion(p: Uint8Array, what: string) {
  if (p.length < 1) throw new LayoutError(`bad ${what}`);
  if (p[0] > LAYOUT_VERSION) throw new LayoutError(`newer ${what}`, true);
  if (p[0] !== LAYOUT_VERSION) throw new LayoutError(`bad ${what}`);
}
export type Env = "development" | "production";
const envByte = (e: Env) => (e === "development" ? 0 : 1);
function byteEnv(b: number): Env {
  if (b === 0) return "development";
  if (b === 1) return "production";
  throw new LayoutError("bad environment");
}
function str8(s: string): Uint8Array {
  const b = utf8(s);
  if (b.length < 1 || b.length > 255) throw new LayoutError("string length");
  return concat(u8(b.length), b);
}

// Challenge v1: layout (1) = 1 | expiresAt u32 | nonce (16). 21 bytes.
export const packChallenge = (expiresAt: number, nonce: Uint8Array) => {
  if (nonce.length !== 16) throw new LayoutError("nonce is 16 bytes");
  return concat(u8(1), u32(expiresAt), nonce);
};
export function unpackChallenge(p: Uint8Array): { expiresAt: number } {
  layoutVersion(p, "challenge");
  if (p.length !== 21) throw new LayoutError("bad challenge");
  return { expiresAt: readU32(p, 1) };
}

// Attested key v1: layout = 1 | expiresAt u32 | attestEnv u8 | category u8 | appId (u8 length + UTF-8) | P-256 point (65).
export type AttestedKey = { expiresAt: number; attestEnv: Env; category: number; appId: string; publicKey: Uint8Array };
export function packAttestedKey(k: AttestedKey): Uint8Array {
  if (k.publicKey.length !== 65 || k.publicKey[0] !== 0x04) throw new LayoutError("want an uncompressed P-256 point");
  if (k.category < 0 || k.category > 255) throw new LayoutError("category");
  return concat(u8(1), u32(k.expiresAt), u8(envByte(k.attestEnv)), u8(k.category), str8(k.appId), k.publicKey);
}
export function unpackAttestedKey(p: Uint8Array): AttestedKey {
  layoutVersion(p, "attested key");
  if (p.length < 8) throw new LayoutError("bad attested key");
  const n = p[7];
  if (n < 1 || p.length !== 8 + n + 65) throw new LayoutError("bad attested key");
  return {
    expiresAt: readU32(p, 1),
    attestEnv: byteEnv(p[5]),
    category: p[6],
    appId: new TextDecoder("utf-8", { fatal: true }).decode(p.subarray(8, 8 + n)),
    publicKey: p.slice(8 + n),
  };
}

// Handle v1: layout = 1 | expiresAt u32 | apnsEnv u8 | appId (u8 length + UTF-8) | token (u8 length + bytes).
export type Handle = { expiresAt: number; apnsEnv: Env; appId: string; token: Uint8Array };
export function packHandle(h: Handle): Uint8Array {
  if (h.token.length < 1 || h.token.length > 255) throw new LayoutError("token length");
  return concat(u8(1), u32(h.expiresAt), u8(envByte(h.apnsEnv)), str8(h.appId), u8(h.token.length), h.token);
}
export function unpackHandle(p: Uint8Array): Handle {
  layoutVersion(p, "handle");
  if (p.length < 7) throw new LayoutError("bad handle");
  const n = p[6];
  if (n < 1 || p.length < 7 + n + 1) throw new LayoutError("bad handle");
  const t = p[7 + n];
  if (t < 1 || p.length !== 8 + n + t) throw new LayoutError("bad handle");
  return {
    expiresAt: readU32(p, 1),
    apnsEnv: byteEnv(p[5]),
    appId: new TextDecoder("utf-8", { fatal: true }).decode(p.subarray(7, 7 + n)),
    token: p.slice(8 + n),
  };
}

// ---------- the APNs provider token (PROTOCOL.md § 7) ----------

export const JWT_WINDOW_S = 20 * 60;
export const windowIat = (nowS: number) => Math.floor(nowS / JWT_WINDOW_S) * JWT_WINDOW_S;

/**
 * ES256 with RFC 6979 nonces, then low-S normalisation (s > n/2 becomes n - s), so every verifier accepts it and
 * any RFC 6979 signer that normalises gives the same bytes. `lowS: false` exists only to show the raw signature.
 */
export function providerToken(scalar: Uint8Array, keyId: string, teamId: string, iat: number, lowS = true): string {
  const header = b64url(utf8(`{"alg":"ES256","kid":${JSON.stringify(keyId)}}`));
  const claims = b64url(utf8(`{"iss":${JSON.stringify(teamId)},"iat":${iat}}`));
  const input = `${header}.${claims}`;
  const sig = p256.sign(utf8(input), scalar, { lowS, prehash: true });
  return `${input}.${b64url(sig)}`;
}
/** True when the 64-byte r ‖ s signature's s is above n/2. */
export const p256N: bigint = p256.Point.CURVE().n;
export const isHighS = (sig: Uint8Array) => BigInt("0x" + hex(sig.subarray(32))) > p256N / 2n;

export const p256PublicKey = (scalar: Uint8Array) => p256.getPublicKey(scalar, false);
export const p256Sign = (msg: Uint8Array, scalar: Uint8Array) => p256.sign(msg, scalar, { lowS: false, prehash: true });

/** PKCS#8 DER for a P-256 key, as Apple's .p8 holds it. Made through WebCrypto from the scalar. */
export async function p256Pkcs8(scalar: Uint8Array): Promise<Uint8Array> {
  const pub = p256PublicKey(scalar);
  const jwk = { kty: "EC", crv: "P-256", d: b64url(scalar), x: b64url(pub.slice(1, 33)), y: b64url(pub.slice(33)), ext: true };
  const k = await subtle.importKey("jwk", jwk, { name: "ECDSA", namedCurve: "P-256" }, true, ["sign"]);
  return new Uint8Array(await subtle.exportKey("pkcs8", k));
}

export async function verifyProviderToken(token: string, publicKey: Uint8Array): Promise<boolean> {
  const [h, c, s] = token.split(".");
  const k = await subtle.importKey("raw", publicKey, { name: "ECDSA", namedCurve: "P-256" }, false, ["verify"]);
  return subtle.verify({ name: "ECDSA", hash: "SHA-256" }, k, unb64url(s), utf8(`${h}.${c}`));
}

// ---------- HPKE, RFC 9180 Base mode, DHKEM(X25519, HKDF-SHA256) / HKDF-SHA256 / ChaCha20-Poly1305 (§ 9) ----------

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

function keySchedule(sharedSecret: Uint8Array, info: Uint8Array) {
  const empty = new Uint8Array(0);
  const pskIdHash = labeledExtract(HPKE_SUITE, empty, "psk_id_hash", empty);
  const infoHash = labeledExtract(HPKE_SUITE, empty, "info_hash", info);
  const ctx = concat(u8(0), pskIdHash, infoHash); // mode_base = 0
  const secret = labeledExtract(HPKE_SUITE, sharedSecret, "secret", empty);
  return {
    key: labeledExpand(HPKE_SUITE, secret, "key", ctx, 32),
    baseNonce: labeledExpand(HPKE_SUITE, secret, "base_nonce", ctx, 12),
    exporterSecret: labeledExpand(HPKE_SUITE, secret, "exp", ctx, 32),
  };
}

function kemSharedSecret(dh: Uint8Array, enc: Uint8Array, pkR: Uint8Array): Uint8Array {
  if (dh.every((x) => x === 0)) throw new Error("X25519 gave all zeros"); // RFC 9180 § 7.1.4
  const eaePrk = labeledExtract(KEM_SUITE, new Uint8Array(0), "eae_prk", dh);
  return labeledExpand(KEM_SUITE, eaePrk, "shared_secret", concat(enc, pkR), 32);
}

/** SetupBaseS with a given ephemeral private key (RFC 9180's DeriveKeyPair is not needed: skE is given). */
export function setupBaseS(pkR: Uint8Array, info: Uint8Array, skE: Uint8Array): HpkeContext {
  const enc = x25519.getPublicKey(skE);
  const sharedSecret = kemSharedSecret(x25519.getSharedSecret(skE, pkR), enc, pkR);
  return { enc, sharedSecret, ...keySchedule(sharedSecret, info) };
}
export function setupBaseR(enc: Uint8Array, skR: Uint8Array, info: Uint8Array): HpkeContext {
  const pkR = x25519.getPublicKey(skR);
  const sharedSecret = kemSharedSecret(x25519.getSharedSecret(skR, enc), enc, pkR);
  return { enc, sharedSecret, ...keySchedule(sharedSecret, info) };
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

// ---------- what the relay sends to Apple (§ 8) ----------

export const APNS_HOST = { development: "api.sandbox.push.apple.com", production: "api.push.apple.com" } as const;
export const apnsPayload = (blob: Uint8Array) => `{"aps":{"content-available":1},"v":1,"blob":"${b64url(blob)}"}`;
export const MAX_BLOB_BYTES = 3000;
