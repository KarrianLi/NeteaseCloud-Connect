"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { createAuth } = require("../lib/auth");
const { observeAccount, createAccountWatcher, parseCookie } = require("../lib/account");

function cookies(uid, token, extra) {
  return "MUSIC_U=" + token + "; __csrf=csrf; NMTID=" + (extra || "x");
}
function host(uid, nick, anonymous) {
  return { uid: uid == null ? "" : String(uid), nickName: nick || "", isAnonymous: anonymous === true };
}

test("account identity follows both the client uid and its current MUSIC_U login", () => {
  const c = "NMTID=1; MUSIC_U=token-a; JSESSIONID-WYYY=abc; MUSIC_U=ignored-duplicate";
  assert.deepEqual(parseCookie(c), { NMTID: "1", MUSIC_U: "token-a", "JSESSIONID-WYYY": "abc" });
  const a = observeAccount(host(1001, "小明"), c);
  assert.equal(a.loggedIn, true);
  assert.equal(a.uid, "1001");
  assert.equal(a.nick, "小明");
  assert.match(a.sid, /^[0-9a-f]{16}$/);
  assert.equal(JSON.stringify(a).includes("token-a"), false, "raw login cookie must never be exposed");

  // Changing an unrelated cookie keeps the same account/session.
  assert.equal(observeAccount(host(1001, "小明"), c + "; NMTID=2").sid, a.sid);
  // A same-uid relogin (new token) is a new session.
  assert.notEqual(observeAccount(host(1001, "小明"), cookies(1001, "token-b")).sid, a.sid);
  // A uid change is immediate even with an old cookie value.
  assert.notEqual(observeAccount(host(1002, "小红"), c).sid, a.sid);
  // The sid survives a bridge restart when the login is unchanged.
  assert.equal(observeAccount(host(1001, "小明"), c).sid, a.sid);
});

test("anonymous, zero/empty uid and missing login cookie are logged out", () => {
  for (const [h, c] of [
    [host(1001, "匿名", true), cookies(1001, "t")],
    [host(0, "x"), cookies(0, "t")],
    [host("", "x"), cookies("", "t")],
    [host("abc", "x"), cookies("abc", "t")],
    [host(1001, "x"), "__csrf=1; NMTID=2"],
    [host(1001, "x"), "MUSIC_U="]
  ]) {
    const a = observeAccount(h, c);
    assert.equal(a.loggedIn, false);
    assert.equal(a.uid, "");
    assert.equal(a.sid, "");
    assert.equal(a.key, "out");
  }
});

test("switching waits for a stable complete uid+cookie pair and never commits a mixed state", () => {
  const w = createAccountWatcher({ settleMs: 650 });
  const a = observeAccount(host(1001, "A"), cookies(1001, "ta"));
  const b = observeAccount(host(1002, "B"), cookies(1002, "tb"));
  const mixedUid = observeAccount(host(1002, "B"), cookies(1001, "ta"));
  const mixedCookie = observeAccount(host(1001, "A"), cookies(1002, "tb"));
  assert.equal(w.observe(a, 0).version, 1);
  assert.equal(w.observe(mixedUid, 100, false).changed, false);
  assert.equal(w.observe(mixedCookie, 200, false).changed, false);
  assert.equal(w.observe(mixedUid, 300, false).pending, true);
  assert.equal(w.observe(b, 400, false).pending, true);
  assert.equal(w.observe(b, 700, false).changed, false);
  const switched = w.observe(b, 1050, false);
  assert.equal(switched.changed, true);
  assert.equal(switched.initial, false);
  assert.equal(switched.version, 2);
  assert.equal(switched.state.uid, "1002");
  assert.equal(w.observe(mixedUid, 1100, false).pending, true, "old cookie with new uid must not commit");
  assert.equal(w.observe(b, 1700, false).changed, false);
});

test("rapid A→B→A does not announce a switch; nickname-only change stays in place", () => {
  const w = createAccountWatcher({ settleMs: 650 });
  const a = observeAccount(host(1, "A"), cookies(1, "ta"));
  const b = observeAccount(host(2, "B"), cookies(2, "tb"));
  w.observe(a, 0);
  w.observe(b, 100);
  const back = w.observe(a, 200);
  assert.equal(back.changed, false);
  assert.equal(back.version, 1);
  assert.equal(w.observe(b, 900).changed, false, "cancelled candidate cannot commit later");
  const rename = w.observe(observeAccount(host(1, "A2"), cookies(1, "ta")), 1000);
  assert.equal(rename.changed, false);
  assert.equal(rename.nickChanged, true);
  assert.equal(rename.state.nick, "A2");
  assert.equal(rename.version, 1);
  assert.equal(w.current().nick, "A2");
});

test("logout and login with a refreshed session are committed", () => {
  const w = createAccountWatcher({ settleMs: 100 });
  const a = observeAccount(host(1, "A"), cookies(1, "ta"));
  const out = observeAccount(host(1, "A"), "");
  w.observe(a, 0);
  const logout = w.observe(out, 20, true);
  assert.equal(logout.changed, true);
  assert.equal(logout.state.loggedIn, false);
  assert.equal(logout.version, 2);
  const relogin = observeAccount(host(1, "A"), cookies(1, "ta-new"));
  assert.equal(w.observe(relogin, 40, false).changed, false);
  assert.equal(w.observe(relogin, 150, false).changed, true);
  assert.equal(w.version(), 3);
});

test("account switching leaves the pairing code, paired devices and auth file untouched", () => {
  const dir = fs.mkdtempSync(path.join(__dirname, ".tmp-account-"));
  try {
    const auth = createAuth(dir);
    const code = auth.pairingCode();
    const claimed = auth.claim(code, "10.0.0.8");
    assert.equal(claimed.ok, true);
    const before = fs.readFileSync(auth.authFile);
    const w = createAccountWatcher({ settleMs: 10 });
    w.observe(observeAccount(host(1, "A"), cookies(1, "ta")), 0);
    w.observe(observeAccount(host(2, "B"), cookies(2, "tb")), 100, true);
    w.observe(observeAccount(host(2, "B"), ""), 200, true);
    assert.equal(auth.pairingCode(), code);
    assert.equal(auth.deviceCount(), 1);
    assert.equal(auth.verify(claimed.token), true);
    assert.equal(auth.verifyRequest({ headers: { "x-device-token": claimed.token } }), true);
    assert.deepEqual(fs.readFileSync(auth.authFile), before);
    assert.equal(fs.readFileSync(auth.codeFile, "utf8").trim(), code);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});
