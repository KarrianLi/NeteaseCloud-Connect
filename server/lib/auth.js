"use strict";
// Local-network device pairing for the NeteaseCloud-Connect bridge.
//
// The bridge listens on the LAN, so every API call (apart from fetching the static
// app and claiming a pairing code) must present a device token. Tokens are random
// 256-bit values; only their SHA-256 hashes are persisted. The short pairing code
// is shown on the PC and is protected against guessing by a per-IP rate limit.
// A fresh 16-digit code is drawn from the OS CSPRNG for every installation.
const fs = require("fs");
const path = require("path");
const crypto = require("crypto");

const MAX_DEVICES = 24;
const MAX_FAILURES = 8;
const FAILURE_WINDOW_MS = 10 * 60 * 1000;
const LOCKOUT_MS = 60 * 1000;
const AUTH_VERSION = 2;
const PAIRING_CODE_DIGITS = 16;

function sha256(value) {
  return crypto.createHash("sha256").update(value).digest("hex");
}

function safeEqualText(a, b) {
  const x = Buffer.from(String(a || ""), "utf8");
  const y = Buffer.from(String(b || ""), "utf8");
  if (x.length !== y.length) return false;
  return crypto.timingSafeEqual(x, y);
}

function isLoopback(address) {
  const a = String(address || "");
  return a === "127.0.0.1" || a === "::1" || a === "::ffff:127.0.0.1";
}

function newPairingChunk() {
  return String(crypto.randomInt(0, 100000000)).padStart(8, "0");
}

function newPairingCode() {
  // Two independent 8-digit CSPRNG draws: uniform over all 10^16 values.
  return newPairingChunk() + newPairingChunk();
}

function readDevices(raw) {
  return raw.filter(function (d) { return d && typeof d.hash === "string" && d.hash.length === 64; })
    .map(function (d) { return { id: String(d.id || ""), hash: d.hash, createdAt: Number(d.createdAt) || Date.now() }; });
}

function createAuth(dataDir, options) {
  const opts = options || {};
  const authFile = path.join(dataDir, "auth.json");
  const codeFile = path.join(dataDir, "pairing-code.txt");
  fs.mkdirSync(dataDir, { recursive: true });

  let data = null;
  try {
    const raw = JSON.parse(fs.readFileSync(authFile, "utf8"));
    if (raw && raw.version === AUTH_VERSION && new RegExp("^\\d{" + PAIRING_CODE_DIGITS + "}$").test(raw.pairingCode || "") && Array.isArray(raw.devices)) {
      data = {
        version: AUTH_VERSION,
        pairingCode: raw.pairingCode,
        devices: readDevices(raw.devices)
      };
    } else if (raw && raw.version === 1 && /^\d{8}$/.test(raw.pairingCode || "") && Array.isArray(raw.devices)) {
      // Upgrade an older install to a fresh, stronger code without unpairing its devices.
      data = { version: AUTH_VERSION, pairingCode: newPairingCode(), devices: readDevices(raw.devices) };
    }
  } catch (e) {
    if (e && e.code !== "ENOENT") {
      try { fs.copyFileSync(authFile, authFile + ".broken-" + Date.now()); } catch (ignore) {}
    }
  }
  if (!data) data = { version: AUTH_VERSION, pairingCode: newPairingCode(), devices: [] };

  function persist() {
    const tmp = authFile + ".tmp";
    fs.writeFileSync(tmp, JSON.stringify(data, null, 2), "utf8");
    fs.renameSync(tmp, authFile);
    fs.writeFileSync(codeFile, data.pairingCode + "\n", "utf8");
  }
  persist();

  const attempts = new Map();

  function tokenFromRequest(req) {
    const direct = req.headers["x-device-token"];
    if (typeof direct === "string" && direct) return direct;
    const auth = req.headers.authorization;
    if (typeof auth === "string" && /^Bearer\s+/i.test(auth)) return auth.replace(/^Bearer\s+/i, "").trim();
    return "";
  }

  function verify(token) {
    if (!token || typeof token !== "string") return false;
    const hash = sha256(token);
    let ok = false;
    for (const d of data.devices) {
      // Hash the same length for every device; keep timing independent of match position.
      if (safeEqualText(hash, d.hash)) ok = true;
    }
    return ok;
  }

  function verifyRequest(req) {
    return verify(tokenFromRequest(req));
  }

  function pruneAttempts(now) {
    if (attempts.size < 200) return;
    for (const [ip, a] of attempts) {
      if ((!a.lockedUntil || a.lockedUntil <= now) && now - a.firstAt > FAILURE_WINDOW_MS) attempts.delete(ip);
    }
  }

  // Returns { ok:true, token, deviceId } or { ok:false, status, error }.
  function claim(rawCode, ip) {
    const now = Date.now();
    const key = String(ip || "unknown");
    let a = attempts.get(key);
    if (a && a.lockedUntil && a.lockedUntil > now) {
      return { ok: false, status: 429, error: "尝试次数过多，请 " + Math.ceil((a.lockedUntil - now) / 1000) + " 秒后再试" };
    }
    if (a && (now - a.firstAt > FAILURE_WINDOW_MS)) a = null;
    if (!a) { a = { count: 0, firstAt: now, lockedUntil: 0 }; attempts.set(key, a); }
    const code = String(rawCode == null ? "" : rawCode).replace(/[\s-]/g, "");
    if (!new RegExp("^\\d{" + PAIRING_CODE_DIGITS + "}$").test(code) || !safeEqualText(code, data.pairingCode)) {
      a.count++;
      if (a.count >= MAX_FAILURES) {
        a.lockedUntil = now + LOCKOUT_MS;
        return { ok: false, status: 429, error: "配对码错误次数过多，请 1 分钟后再试" };
      }
      return { ok: false, status: 401, error: "配对码不正确" };
    }
    attempts.delete(key);
    pruneAttempts(now);
    const token = crypto.randomBytes(32).toString("hex");
    const device = { id: crypto.randomBytes(8).toString("hex"), hash: sha256(token), createdAt: now };
    data.devices.push(device);
    while (data.devices.length > MAX_DEVICES) data.devices.shift();
    persist();
    if (opts.onClaim) { try { opts.onClaim(device); } catch (e) {} }
    return { ok: true, token: token, deviceId: device.id };
  }

  function revokeAll() {
    data.devices = [];
    persist();
  }

  return {
    authFile: authFile,
    codeFile: codeFile,
    isLoopback: isLoopback,
    pairingCode: function () { return data.pairingCode; },
    deviceCount: function () { return data.devices.length; },
    tokenFromRequest: tokenFromRequest,
    verify: verify,
    verifyRequest: verifyRequest,
    claim: claim,
    revokeAll: revokeAll
  };
}

module.exports = { createAuth: createAuth, sha256: sha256, safeEqualText: safeEqualText };
