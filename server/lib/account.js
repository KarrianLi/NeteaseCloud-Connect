"use strict";
// Follow the account logged in to the desktop client without involving pairing.
// The watcher deliberately knows nothing about auth.json or device tokens.
const crypto = require("crypto");

const LOGIN_REQUIRED = "电脑端网易云音乐未登录，请先在电脑上登录";

function sha256(value) {
  return crypto.createHash("sha256").update(String(value)).digest("hex");
}

function parseCookie(header) {
  const out = {};
  String(header || "").split(";").forEach(function (part) {
    const i = part.indexOf("=");
    if (i < 0) return;
    const name = part.slice(0, i).trim();
    if (name && !Object.prototype.hasOwnProperty.call(out, name)) out[name] = part.slice(i + 1).trim();
  });
  return out;
}

// Combine the live store host and the client's current login cookie.
// A partially updated client (new uid but old cookie, or vice versa) therefore
// has a different key from the committed account and is held as a candidate.
function observeAccount(host, cookieHeader) {
  const h = host && typeof host === "object" ? host : {};
  const rawUid = String(h.uid == null ? "" : h.uid).trim();
  const token = parseCookie(cookieHeader).MUSIC_U || "";
  const validUid = /^\d+$/.test(rawUid) && rawUid !== "0";
  if (h.isAnonymous === true || !validUid || !token) {
    return { loggedIn: false, uid: "", nick: "", key: "out", sid: "" };
  }
  const key = rawUid + ":" + sha256(token);
  return {
    loggedIn: true,
    uid: rawUid,
    nick: String(h.nickName || h.userName || "").trim(),
    key: key,
    // Stable across bridge restarts with the same login, different on switch/logout.
    sid: sha256("account-session:" + key).slice(0, 16)
  };
}

function copyIdentity(x) {
  return { loggedIn: x.loggedIn, uid: x.uid, nick: x.nick, key: x.key, sid: x.sid };
}

function createAccountWatcher(options) {
  const opts = options || {};
  const settleMs = Math.max(0, Number(opts.settleMs == null ? 650 : opts.settleMs));
  let current = null;
  let pending = null;
  let pendingSince = 0;
  let version = 0;

  function commit(obs, initial) {
    const previous = current;
    current = copyIdentity(obs);
    pending = null;
    pendingSince = 0;
    version++;
    return {
      changed: true, initial: !!initial, previous: previous,
      state: copyIdentity(current), version: version, nickChanged: false, pending: false
    };
  }

  return {
    observe: function (obs, now, immediate) {
      const t = now == null ? Date.now() : Number(now);
      if (!current) return commit(obs, true);
      if (obs.key === current.key) {
        pending = null;
        pendingSince = 0;
        let nickChanged = false;
        if (obs.nick !== current.nick) {
          current.nick = obs.nick;
          nickChanged = true;
        }
        return {
          changed: false, initial: false, state: copyIdentity(current),
          version: version, nickChanged: nickChanged, pending: false
        };
      }
      if (immediate) return commit(obs, false);
      if (!pending || pending.key !== obs.key) {
        pending = copyIdentity(obs);
        pendingSince = t;
      } else {
        pending.nick = obs.nick;
      }
      if (t - pendingSince < settleMs) {
        return {
          changed: false, initial: false, state: copyIdentity(current),
          version: version, nickChanged: false, pending: true
        };
      }
      return commit(pending, false);
    },
    current: function () { return current ? copyIdentity(current) : null; },
    version: function () { return version; }
  };
}

module.exports = { LOGIN_REQUIRED, parseCookie, observeAccount, createAccountWatcher };
