// Offline Chrome service worker simulation. fetch records calls in memory.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const script = new vm.Script(fs.readFileSync(path.join(__dirname, "../browser-extension/background.js"), "utf8"));
const id = "abcdefghijklmnopabcdefghijklmnop";
const selection = { type: "snaptranslate.selection", text: "𠮷\nexample", screenX: -80, screenY: 50,
  capturedAt: 10000, tooLong: false, rectLeft: -102, rectRight: -80, rectTop: 16, rectBottom: 50 };
const sender = { id, frameId: 0, tab: { active: true }, documentLifecycle: "active" };
const settle = () => new Promise(resolve => setImmediate(resolve));

function worker() {
  let receive;
  const timers = new Set();
  const requests = [];
  const replies = [];
  script.runInNewContext({
    chrome: { runtime: { id, onMessage: { addListener(handler) { receive = handler; } } } },
    AbortController, Date: { now: () => 10000 },
    setTimeout(handler, delay) {
      assert.equal(delay, 1000);
      timers.add(handler);
      return handler;
    },
    clearTimeout(handler) { timers.delete(handler); },
    fetch(url, options) {
      return new Promise((resolve, reject) => {
        options.signal.addEventListener("abort", () => reject(new Error("aborted")));
        requests.push({ url, options, resolve, reject });
      });
    }
  });
  return {
    requests, timers, replies,
    send(message = {}, source = {}) {
      return receive({ ...selection, ...message }, { ...sender, ...source }, r => replies.push(r.ok));
    }
  };
}

test("only active top-level content scripts in this extension may send", () => {
  const w = worker();
  for (const source of [{ id: "other" }, { frameId: 1 }, { tab: null }, { tab: { active: false } },
    { documentLifecycle: "prerender" }, { documentLifecycle: "cached" }]) {
    assert.equal(w.send({}, source), false);
  }
  assert.equal(w.requests.length, 0);
});

test("ignore malformed, stale or oversized messages before fetching", () => {
  const w = worker();
  for (const msg of [{ type: "other" }, { text: "" }, { text: "x".repeat(12001) }, { text: "x\ud800" },
    { capturedAt: 8999 }, { capturedAt: 10101 }, { capturedAt: null }, { screenX: 0.1 },
    { screenY: 2147483647 }, { rectLeft: { unexpected: "data" } }, { tooLong: true }]) {
    assert.equal(w.send(msg), false);
  }
  assert.equal(w.requests.length, 0);
});

test("fixed loopback endpoint receives selection only, with no credentials or redirects", async () => {
  const w = worker();
  assert.equal(w.send({ url:"https://example.org", title:"private" }), true);
  const [{ url, options, resolve }] = w.requests;
  assert.equal(url, "http://127.0.0.1:49387/selection");
  assert.equal(options.method, "POST");
  assert.equal(options.redirect, "error");
  assert.equal(options.credentials, "omit");
  assert.equal(options.cache, "no-store");
  assert.equal(options.headers["X-SnapTranslate-Extension"], id);
  const {type, ...body} = selection;
  assert.deepEqual(JSON.parse(options.body), body);
  resolve({ok:true});
  await settle();
  assert.deepEqual(w.replies, [true]);
  assert.equal(w.timers.size, 0);
});

test("newer gesture aborts older fetch and rejects duplicates without cancelling the winner", async () => {
  const w = worker();
  assert.equal(w.send(), true);
  assert.equal(w.send({ capturedAt: 10005, text: "latest" }), true);
  assert.equal(w.send({ capturedAt: 10005 }), false);
  assert.equal(w.send({ capturedAt: 9999 }), false);
  await settle();
  assert.equal(w.requests.length, 2);
  assert.equal(w.requests[0].options.signal.aborted, true);
  assert.equal(w.requests[1].options.signal.aborted, false);
  assert.equal(w.timers.size, 1);
  w.requests[1].resolve({ok:true});
  await settle();
  assert.deepEqual(w.replies, [false, true]);
  assert.equal(w.timers.size, 0);
});

test("oversize marker has no text and a stalled local fetch releases the channel", async () => {
  const w = worker();
  assert.equal(w.send({ tooLong: true, text: "" }), true);
  assert.equal(JSON.parse(w.requests[0].options.body).text, "");
  for (const expire of w.timers) expire();
  await settle();
  assert.deepEqual(w.replies, [false]);
  assert.equal(w.timers.size, 0);
});
