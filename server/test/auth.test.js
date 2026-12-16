"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { createAuth } = require("../lib/auth");

function tempDir() {
  // Keep test data beside the test so it also works in sandboxes that block the
  // system temp directory. Each test removes its own directory in finally.
  return fs.mkdtempSync(path.join(__dirname, ".tmp-auth-"));
}

test("pairing code is stored for the PC and tokens are persisted only as hashes", () => {
  const dir = tempDir();
  try {
    const auth = createAuth(dir);
    const code = auth.pairingCode();
    assert.match(code, /^\d{16}$/);
    assert.equal(fs.readFileSync(auth.codeFile, "utf8").trim(), code);
    assert.equal(auth.verify("not-a-token"), false);
    assert.equal(auth.claim("not-a-code", "10.0.0.2").ok, false);
    assert.equal(auth.claim("bad", "10.0.0.3").ok, false);

    const result = auth.claim(code, "10.0.0.4");
    assert.equal(result.ok, true);
    assert.match(result.token, /^[0-9a-f]{64}$/);
    assert.equal(auth.verify(result.token), true);
    assert.equal(auth.verifyRequest({ headers: { "x-device-token": result.token } }), true);
    assert.equal(auth.verifyRequest({ headers: { authorization: "Bearer " + result.token } }), true);
    assert.equal(auth.deviceCount(), 1);

    const disk = fs.readFileSync(auth.authFile, "utf8");
    assert.equal(disk.includes(result.token), false);
    assert.equal(JSON.parse(disk).devices[0].hash, require("../lib/auth").sha256(result.token));

    const reloaded = createAuth(dir);
    assert.equal(reloaded.pairingCode(), code);
    assert.equal(reloaded.verify(result.token), true);
    reloaded.revokeAll();
    assert.equal(reloaded.verify(result.token), false);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test("every installation generates an independent 16-digit random pairing code", () => {
  const dirs = [];
  try {
    const codes = new Set();
    for (let i = 0; i < 64; i++) {
      const dir = tempDir();
      dirs.push(dir);
      const code = createAuth(dir).pairingCode();
      assert.match(code, /^\d{16}$/);
      assert.equal(fs.readFileSync(path.join(dir, "pairing-code.txt"), "utf8").trim(), code);
      codes.add(code);
    }
    assert.equal(codes.size, dirs.length, "fresh installations must not share a pairing code");
  } finally {
    for (const dir of dirs) fs.rmSync(dir, { recursive: true, force: true });
  }
});

test("legacy 8-digit pairing data migrates to a fresh code while keeping paired devices", () => {
  const dir = tempDir();
  try {
    const legacyToken = "legacy-device-token";
    const legacyHash = require("../lib/auth").sha256(legacyToken);
    fs.writeFileSync(path.join(dir, "auth.json"), JSON.stringify({
      version: 1,
      pairingCode: "12345678",
      devices: [{ id: "old-phone", hash: legacyHash, createdAt: 1234 }]
    }), "utf8");

    const auth = createAuth(dir);
    const code = auth.pairingCode();
    assert.match(code, /^\d{16}$/);
    assert.notEqual(code, "12345678");
    assert.equal(auth.verify(legacyToken), true);
    assert.equal(auth.deviceCount(), 1);
    assert.equal(auth.claim("12345678", "10.0.0.5").ok, false);
    const disk = JSON.parse(fs.readFileSync(auth.authFile, "utf8"));
    assert.equal(disk.version, 2);
    assert.equal(disk.pairingCode, code);
    assert.equal(disk.devices[0].hash, legacyHash);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test("pairing guesses are rate limited per source address", () => {
  const dir = tempDir();
  try {
    const auth = createAuth(dir);
    const code = auth.pairingCode();
    const wrong = code === "0000000000000000" ? "1111111111111111" : "0000000000000000";
    for (let i = 0; i < 7; i++) {
      assert.equal(auth.claim(wrong, "10.0.0.9").status, 401);
    }
    assert.equal(auth.claim(wrong, "10.0.0.9").status, 429);
    assert.equal(auth.claim(code, "10.0.0.9").status, 429, "locked address cannot claim even with the right code");
    assert.equal(auth.claim(code, "10.0.0.10").ok, true, "other devices are not locked out");
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test("loopback detection accepts IPv4 and IPv6 local addresses only", () => {
  const dir = tempDir();
  try {
    const auth = createAuth(dir);
    assert.equal(auth.isLoopback("127.0.0.1"), true);
    assert.equal(auth.isLoopback("::1"), true);
    assert.equal(auth.isLoopback("::ffff:127.0.0.1"), true);
    assert.equal(auth.isLoopback("192.168.1.20"), false);
    assert.equal(auth.isLoopback("127.0.0.2"), false);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});
