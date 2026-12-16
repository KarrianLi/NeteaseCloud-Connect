"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const { EventEmitter } = require("node:events");
const { PassThrough, Writable } = require("node:stream");
const { ScreenService } = require("../lib/screen");

class FakeHelper extends EventEmitter {
  constructor() {
    super();
    this.stdout = new PassThrough();
    this.stderr = new PassThrough();
    this.lines = [];
    const self = this;
    this.stdin = new Writable({
      write(chunk, encoding, callback) {
        self.lines.push(chunk.toString("utf8"));
        callback();
      }
    });
    this.stdin.on("error", function () {});
    this.killed = false;
  }
  kill() { this.killed = true; }
  send(message) { this.stdout.write(JSON.stringify(message) + "\n"); }
  lastCommand() { return JSON.parse(this.lines[this.lines.length - 1]); }
}

function serviceWithFake() {
  let fake = null;
  const service = new ScreenService({
    exePath: "fake-screen-guard",
    existsSync: function () { return true; },
    hotkey: "",
    spawn: function () { fake = new FakeHelper(); return fake; }
  });
  service.start();
  return { service: service, fake: fake };
}

function tick() { return new Promise(function (resolve) { setImmediate(resolve); }); }

test("off and on are serialized and status follows native events", async () => {
  const { service, fake } = serviceWithFake();
  try {
    const off = service.turnOff();
    const offCmd = fake.lastCommand();
    assert.equal(offCmd.cmd, "off");
    // A wake request queues behind the in-flight off command.
    const on = service.turnOn();
    assert.equal(fake.lines.length, 1);

    fake.send({ type: "event", available: true, state: "pending", guard: "on", display: "on", reason: "off_requested" });
    fake.send({ type: "event", available: true, state: "guarded", guard: "on", display: "off", reason: "display_off" });
    fake.send({ type: "response", id: offCmd.id, ok: true });
    const offStatus = await off;
    assert.equal(offStatus.state, "guarded");
    assert.equal(offStatus.guard, "on");
    assert.equal(offStatus.display, "off");

    await tick();
    const onCmd = fake.lastCommand();
    assert.equal(onCmd.cmd, "on");
    fake.send({ type: "event", available: true, state: "awake", guard: "off", display: "on", reason: "remote" });
    fake.send({ type: "response", id: onCmd.id, ok: true });
    const onStatus = await on;
    assert.equal(onStatus.state, "awake");
    assert.equal(onStatus.guard, "off");
  } finally {
    const stopped = service.stop();
    assert.equal(fake.lastCommand().cmd, "shutdown");
    fake.emit("close", 0, null);
    await stopped;
  }
});

test("helper failure during off rejects the request and fails open", async () => {
  const { service, fake } = serviceWithFake();
  try {
    const off = service.turnOff();
    assert.equal(fake.lastCommand().cmd, "off");
    fake.emit("close", 1, null);
    await assert.rejects(off, function (err) { return err.code === "HELPER_EXITED"; });
    assert.equal(service.snapshot().state, "awake");
    assert.equal(service.snapshot().available, false);
    assert.equal(service.snapshot().errorCode, "HELPER_EXITED");
  } finally {
    await service.stop();
  }
});
