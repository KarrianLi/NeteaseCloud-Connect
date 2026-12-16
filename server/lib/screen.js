"use strict";
// Supervises native/screen-guard.exe and exposes a small, serialized request API.
//
// The native helper (not this process) owns the display guard. That keeps the PC
// responsive while every phone is asleep and means refreshing/closing the WebView
// cannot cancel the guard. If the helper dies, the bridge deliberately wakes the
// display through its replacement and reports an unavailable state (fail-open).
const path = require("path");
const fs = require("fs");
const { spawn } = require("child_process");
const { EventEmitter } = require("events");

const MESSAGES = {
  DISPLAY_NOTIFY_UNAVAILABLE: "当前 Windows 会话不支持显示器电源通知，无法使用远程关屏",
  INPUT_HOOK_FAILED: "无法监听本机键鼠输入，已取消关屏",
  DISPLAY_NO_RESPONSE: "显示器没有响应关屏指令，已恢复亮屏",
  DISPLAY_KEEPS_WAKING: "屏幕被反复唤醒，已自动退出关屏守护",
  INPUT_CANCELLED: "检测到本机键鼠输入，已取消关屏",
  HELPER_TIMEOUT: "屏幕助手响应超时，已自动恢复亮屏",
  HELPER_EXITED: "屏幕助手意外退出，已恢复系统正常显示控制",
  HELPER_UNAVAILABLE: "屏幕助手正在启动，请稍后重试",
  HELPER_MISSING: "缺少屏幕助手组件，请重新运行 install.bat 或重新下载项目",
  BUSY: "正在处理另一个屏幕请求"
};

class ScreenError extends Error {
  constructor(code, message) {
    super(message || MESSAGES[code] || "屏幕操作失败");
    this.name = "ScreenError";
    this.code = code || "SCREEN_ERROR";
  }
}

function friendly(code, fallback) {
  return MESSAGES[code] || fallback || "屏幕操作失败";
}

const FRESH_STATUS = {
  available: false,
  state: "awake",
  guard: "off",
  display: "unknown",
  reason: "starting",
  errorCode: "",
  hotkey: "Ctrl+Alt+Shift+F10",
  hotkeyRegistered: false
};

class ScreenService extends EventEmitter {
  constructor(options) {
    super();
    const opts = options || {};
    this.exePath = opts.exePath || path.join(__dirname, "..", "native", "screen-guard.exe");
    this.hotkey = opts.hotkey === undefined ? (process.env.SCREEN_HOTKEY || "Ctrl+Alt+Shift+F10") : opts.hotkey;
    this.log = opts.log || function () {};
    this._spawn = opts.spawn || spawn;
    this._exists = opts.existsSync || fs.existsSync;
    this.proc = null;
    this.ready = false;
    this.stopping = false;
    this.status = Object.assign({}, FRESH_STATUS, { hotkey: this.hotkey || "" });
    this.pending = null;
    this.queue = [];
    this.seq = 0;
    this.buffer = "";
    this.restartTimer = null;
    this.restartDelay = 1000;
    this.wakeAfterRestart = false;
    this.stopWaiters = [];
    this._logBudget = "";
  }

  start() {
    this.stopping = false;
    this._spawnHelper();
  }

  snapshot() {
    return Object.assign({}, this.status);
  }

  _setStatus(fields) {
    const next = Object.assign({}, this.status, fields);
    const changed = Object.keys(next).some((k) => next[k] !== this.status[k]);
    this.status = next;
    if (changed) {
      try { this.emit("status", this.snapshot()); } catch (e) {}
    }
  }

  _spawnHelper() {
    if (this.stopping || this.proc) return;
    this.buffer = "";
    if (!this._exists(this.exePath)) {
      this._setStatus({
        available: false, state: "awake", guard: "off", display: "unknown",
        reason: "helper_missing", errorCode: "HELPER_MISSING", hotkeyRegistered: false
      });
      this._scheduleRestart(30000);
      return;
    }
    const args = [];
    if (this.hotkey) args.push("--hotkey", this.hotkey);
    let proc;
    try {
      proc = this._spawn(this.exePath, args, { windowsHide: true, stdio: ["pipe", "pipe", "pipe"] });
    } catch (e) {
      this._scheduleRestart(5000);
      return;
    }
    this.proc = proc;
    this.ready = false;
    this._setStatus({ available: false, reason: "starting", errorCode: "" });

    let settled = false;
    const down = (why) => {
      if (settled) return;
      settled = true;
      this._handleDown(proc, why);
    };
    try {
      proc.stdout.setEncoding("utf8");
      proc.stdout.on("data", (chunk) => {
        if (proc !== this.proc) return;
        this.buffer += chunk;
        let nl;
        while ((nl = this.buffer.indexOf("\n")) >= 0) {
          const line = this.buffer.slice(0, nl).trim();
          this.buffer = this.buffer.slice(nl + 1);
          if (line) this._onLine(line);
          if (proc !== this.proc) break;
        }
      });
      proc.stderr.setEncoding("utf8");
      proc.stderr.on("data", (chunk) => {
        const text = String(chunk || "").trim();
        if (text) this.log("[screen] helper: " + text.slice(0, 300));
      });
      proc.stdin.on("error", () => {});
    } catch (e) {
      down("stdio_error");
      try { proc.kill(); } catch (ignore) {}
      return;
    }
    proc.on("error", (err) => {
      this.log("[screen] spawn error: " + String((err && err.message) || err));
      down("spawn_error");
    });
    proc.on("close", (code, signal) => {
      if (proc === this.proc && this.ready) {
        this.log("[screen] helper exited code=" + code + " signal=" + (signal || ""));
      }
      down("helper_exited");
    });
    // A live child also emits "spawn". No stdout event is needed before sending the
    // first command: Node buffers stdin writes until the pipe is established.
    this.ready = true;
    if (this.wakeAfterRestart) {
      this.wakeAfterRestart = false;
      this._enqueue("on", true);
    }
    this._pump();
  }

  _scheduleRestart(delay) {
    if (this.stopping || this.restartTimer) return;
    const wait = Math.max(200, delay || this.restartDelay);
    this.restartTimer = setTimeout(() => {
      this.restartTimer = null;
      this._spawnHelper();
    }, wait);
    this.restartDelay = Math.min(10000, this.restartDelay * 2);
  }

  _handleDown(proc, why) {
    if (proc !== this.proc) return;
    const wasGuarding = this.status.state === "guarded" || this.status.state === "pending" || this.status.guard === "on";
    const initialized = this.status.reason !== "starting";
    if (wasGuarding) this.wakeAfterRestart = true;
    this.proc = null;
    this.ready = false;
    this.buffer = "";
    const pending = this.pending;
    this.pending = null;
    if (pending) {
      clearTimeout(pending.timer);
      pending.reject(new ScreenError("HELPER_EXITED", friendly("HELPER_EXITED")));
    }
    while (this.queue.length) {
      const item = this.queue.shift();
      clearTimeout(item.timer);
      if (!item.internal) item.reject(new ScreenError("HELPER_UNAVAILABLE", friendly("HELPER_UNAVAILABLE")));
    }
    this._setStatus({
      available: false, state: "awake", guard: "off", display: "unknown",
      reason: "helper_exited", errorCode: "HELPER_EXITED", hotkeyRegistered: false
    });
    if (initialized) this.log("[screen] guard fail-open (" + why + "); restarting helper");
    if (!this.stopping) this._scheduleRestart();
    else this._finishStop();
  }

  _onLine(line) {
    let msg;
    try { msg = JSON.parse(line); } catch (e) { return; }
    if (!msg || typeof msg !== "object") return;
    if (msg.type === "event") {
      if (msg.reason === "init") this.restartDelay = 1000;
      this._setStatus({
        available: !!msg.available,
        state: msg.state || "awake",
        guard: msg.guard || "off",
        display: msg.display || "unknown",
        reason: msg.reason || "",
        errorCode: msg.errorCode || "",
        hotkey: msg.hotkey || this.hotkey || "",
        hotkeyRegistered: !!msg.hotkeyRegistered
      });
      if (msg.reason && !/^display_(on|off|dimmed)$/.test(msg.reason)) {
        this.log("[screen] state=" + msg.state + " display=" + msg.display + " reason=" + msg.reason +
          (msg.errorCode ? " code=" + msg.errorCode : ""));
      }
      return;
    }
    if (msg.type === "log") {
      const text = String(msg.message || "");
      if (text && text !== this._logBudget) {
        this._logBudget = text;
        this.log("[screen] " + text.slice(0, 300));
      }
      return;
    }
    if (msg.type === "response") {
      const p = this.pending;
      if (!p || p.id !== msg.id) return;
      clearTimeout(p.timer);
      this.pending = null;
      if (p.internal) {
        // internal wake has no caller to resolve
      } else if (msg.ok) {
        p.resolve(Object.assign({}, this.status));
      } else {
        const code = msg.code || "SCREEN_ERROR";
        p.reject(new ScreenError(code, friendly(code, msg.error)));
      }
      this._pump();
    }
  }

  _pump() {
    if (this.pending || !this.ready || !this.proc || this.stopping) return;
    const item = this.queue.shift();
    if (!item) return;
    this.pending = item;
    const timeoutMs = item.cmd === "off" ? 9000 : 4000;
    item.timer = setTimeout(() => {
      if (this.pending !== item) return;
      const p = this.pending;
      this.pending = null;
      const proc = this.proc;
      if (!p.internal) p.reject(new ScreenError("HELPER_TIMEOUT", friendly("HELPER_TIMEOUT")));
      if (proc) {
        try { proc.kill(); } catch (e) {}
        this._handleDown(proc, "timeout");
      }
    }, timeoutMs);
    try {
      this.proc.stdin.write(JSON.stringify({ id: item.id, cmd: item.cmd }) + "\n");
    } catch (e) {
      clearTimeout(item.timer);
      this.pending = null;
      if (!item.internal) item.reject(new ScreenError("HELPER_EXITED", friendly("HELPER_EXITED")));
      const proc = this.proc;
      if (proc) {
        try { proc.kill(); } catch (ignore) {}
        this._handleDown(proc, "write_error");
      }
    }
  }

  _enqueue(cmd, internal) {
    return new Promise((resolve, reject) => {
      const item = { id: ++this.seq, cmd: cmd, resolve: resolve, reject: reject, internal: !!internal, timer: null };
      this.queue.push(item);
      this._pump();
    });
  }

  _request(cmd) {
    if (this.stopping) return Promise.reject(new ScreenError("HELPER_UNAVAILABLE", friendly("HELPER_UNAVAILABLE")));
    if (!this.proc || !this.ready) return Promise.reject(new ScreenError("HELPER_UNAVAILABLE", friendly("HELPER_UNAVAILABLE")));
    return this._enqueue(cmd, false);
  }

  // Do not name these on()/off(): EventEmitter owns those names and the bridge
  // subscribes to "status" events through .on().
  turnOff() { return this._request("off"); }
  turnOn() { return this._request("on"); }

  stop() {
    if (this.stopping) return Promise.resolve();
    this.stopping = true;
    if (this.restartTimer) { clearTimeout(this.restartTimer); this.restartTimer = null; }
    while (this.queue.length) {
      const item = this.queue.shift();
      clearTimeout(item.timer);
      if (!item.internal) item.reject(new ScreenError("HELPER_UNAVAILABLE", friendly("HELPER_UNAVAILABLE")));
    }
    if (this.pending) {
      clearTimeout(this.pending.timer);
      if (!this.pending.internal) this.pending.reject(new ScreenError("HELPER_UNAVAILABLE", friendly("HELPER_UNAVAILABLE")));
      this.pending = null;
    }
    const proc = this.proc;
    if (!proc) return Promise.resolve();
    return new Promise((resolve) => {
      this.stopWaiters.push(resolve);
      try {
        proc.stdin.write(JSON.stringify({ id: ++this.seq, cmd: "shutdown" }) + "\n");
      } catch (e) {}
      const killTimer = setTimeout(() => {
        try { proc.kill(); } catch (e) {}
        if (this.proc === proc) this._handleDown(proc, "stop_timeout");
      }, 1200);
      if (typeof killTimer.unref === "function") killTimer.unref();
      proc.once("close", () => {
        clearTimeout(killTimer);
        if (this.proc === proc) this._handleDown(proc, "stopped");
        else this._finishStop();
      });
    });
  }

  _finishStop() {
    const waiters = this.stopWaiters;
    this.stopWaiters = [];
    waiters.forEach((resolve) => { try { resolve(); } catch (e) {} });
  }
}

module.exports = { ScreenService: ScreenService, ScreenError: ScreenError, MESSAGES: MESSAGES };
