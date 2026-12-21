// Deterministic event/time replay. Pass a second content.js as an optional baseline.
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const assert = require("node:assert/strict");

class HTMLInputElement {
  nodeType = 1;
  type = "text";
  value = "First line\nSecond line";
  selectionStart = 0;
  selectionEnd = this.value.length;
  getBoundingClientRect() { return { left: 1, right: 81, top: 1, bottom: 41 }; }
}
class HTMLTextAreaElement extends HTMLInputElement {}

function replay(script, scenario) {
  const messages = [];
  const listeners = {};
  const timers = new Map();
  let now = 10000, seq = 0;
  function advance(ms) {
    const until = now + ms;
    for (;;) {
      const due = [...timers.values()].filter(t => t.deadline <= until).sort((a, b) => a.deadline - b.deadline)[0];
      if (!due) break;
      now = due.deadline;
      timers.delete(due.id);
      due.callback();
    }
    now = until;
  }
  const area = { nodeType: 1 };
  const doc = {
    hasFocus: () => true, activeElement: area,
    addEventListener: (type, fn) => { listeners[type] = fn; }
  };
  const selection = { isCollapsed: false, rangeCount: 1, value: "translate", toString() { return this.value; },
    getRangeAt() { return {getClientRects() { return [
      {left: 5, right: 55, top: 5, bottom: 23, width: 50, height: 18},
      {left: 5, right: 55, top: 42, bottom: 60, width: 50, height: 18}
    ]; }}; }
  };
  script.runInNewContext({
    Date: {now: () => now}, document: doc, Node: {ELEMENT_NODE: 1}, HTMLInputElement, HTMLTextAreaElement,
    chrome: {runtime: {sendMessage: m => messages.push({...m, time: now - 10000})}},
    window: {screenX: 10, screenY: 10, getSelection: () => selection,
      addEventListener: doc.addEventListener, getComputedStyle: element => ({webkitTextSecurity: element.mask}),
      setTimeout(callback, delay) { const id = ++seq; timers.set(id, {id, deadline: now + delay, callback}); return id; },
      clearTimeout(id) { timers.delete(id); }
    }
  });
  const fire = (type, options = {}) => listeners[type]?.({target: doc.activeElement, isTrusted: true,
    ...(type.startsWith("pointer") || type === "dblclick" ? {
      button: 0, pointerId: 1, clientX: type === "pointerdown" ? 6 : 22, clientY: 14, screenX: 32, screenY: 24
    } : {}), ...options});
  scenario({fire, advance, doc, selection});
  advance(500);
  return messages;
}

const release = ({fire}, options) => { fire("pointerdown"); fire("pointerup", options); };
const keyboard = ({fire}, options = {key: "ArrowLeft", shiftKey: true}) => {
  fire("keydown", options); fire("keyup", options);
};
const scenarios = [
  ["drag", release, m => m.text === "translate"],
  ["double-click", ({fire}) => { release({fire}, {clientX: 6}); fire("dblclick"); }, m => m.text === "translate"],
  ["trailing change", ({fire, advance}) => { release({fire}); advance(5); fire("selectionchange"); }, m => m.text === "translate"],
  ["keyboard", keyboard, m => m.text === "translate"],
  ["reverse drag", release, m => m.rectTop === 15],
  ["multiline", ({doc, fire}) => { doc.activeElement = new HTMLTextAreaElement(); release({fire}); },
    m => m.text === "First line\nSecond line"],
  ["Chinese punctuation", ({selection, fire}) => { selection.value = "你好，拾译！"; release({fire}); },
    m => m.text === "你好，拾译！"],
  ["long Unicode", ({selection, fire}) => { selection.value = "x".repeat(3999) + "😀 tail"; release({fire}); },
    m => m.text === "x".repeat(3999) + "😀 tail"],
  ["overflow", ({selection, fire}) => { selection.value = "字".repeat(12001); release({fire}); },
    m => m.text === "" && m.tooLong],
  ["stale input", ({doc, fire}) => {
    doc.activeElement = Object.assign(new HTMLInputElement(), { value: "fresh", selectionEnd: 5 });
    release({fire}, {target: new HTMLInputElement()});
  }, m => m.text === "fresh"],
  ["collapsed input", ({doc, fire}) => {
    doc.activeElement = Object.assign(new HTMLInputElement(), {selectionEnd: 0}); release({fire});
  }, null],
  ["right mouse", ({fire}) => release({fire}, {button: 2}), null],
  ["Ctrl+C does not resend selection", ({fire}) => fire("keyup", {key: "c", ctrlKey: true}), null],
  ["inactive tab", ({doc, fire}) => { doc.hasFocus = () => false; release({fire}); }, null],
  ["password", ({doc, fire}) => {
    doc.activeElement = Object.assign(new HTMLInputElement(), {type: "password"}); release({fire});
  }, null],
  ["delayed duplicate", ({fire, advance}) => { release({fire}); advance(180); fire("selectionchange"); }, m => m.text === "translate"],
  ["new gesture", ({fire, advance, selection}) => {
    release({fire}); advance(12); fire("pointerdown"); selection.value = "new"; fire("pointerup");
  }, m => m.text === "new"],
  ["scripted select", ({fire}) => fire("select"), null],
  ["scripted selectionchange", ({fire}) => fire("selectionchange"), null],
  ["synthetic drag", ({fire}) => release({fire}, {isTrusted: false}), null],
  ["synthetic double click", ({fire}) => fire("dblclick", {isTrusted: false}), null],
  ["single click over old selection", ({fire}) => release({fire}, {clientX: 6}), null],
  ["cancelled drag", ({fire}) => { fire("pointerdown"); fire("pointercancel"); fire("pointerup"); }, null],
  ["different pointer", ({fire}) => release({fire}, {pointerId: 3}), null],
  ["lost focus then regained", ({fire}) => { release({fire}); fire("blur"); }, null],
  ["page hidden", ({fire}) => { release({fire}); fire("pagehide"); }, null],
  ["new focused control", ({fire, doc}) => { release({fire}); doc.activeElement = new HTMLInputElement(); }, null],
  ["changed control before release", ({fire, doc}) => {
    fire("pointerdown"); doc.activeElement = new HTMLInputElement(); fire("pointerup");
  }, null],
  ["unsupported input never falls back to page", ({fire, doc}) => {
    doc.activeElement = Object.assign(new HTMLInputElement(), {type: "number", selectionStart: null, selectionEnd: null});
    release({fire});
  }, null],
  ["broken Unicode", ({fire, selection}) => { selection.value = "test\ud800"; release({fire}); }, null],
  ["CRLF expansion at limit", ({fire, selection}) => {
    selection.value = "x".repeat(11998) + "\ny"; release({fire});
  }, m => m.text === "" && m.tooLong],
  ["selection replaced", ({fire, selection}) => {
    release({fire}); selection.focusOffset = 6; selection.value = "script";
  }, null],
  ["password at drag start", ({fire, doc}) => {
    doc.activeElement = Object.assign(new HTMLInputElement(), {type: "password"});
    fire("pointerdown"); doc.activeElement.type = "text"; fire("pointerup");
  }, null],
  ["masked text field", ({fire, doc}) => {
    doc.activeElement = Object.assign(new HTMLInputElement(), {mask: "disc"}); release({fire});
  }, null],
  ["OTP textarea", ({fire, doc}) => {
    doc.activeElement = Object.assign(new HTMLTextAreaElement(), {autocomplete: "one-time-code"}); release({fire});
  }, null],
  ["plain arrow", ({fire}) => keyboard({fire}, {key:"ArrowLeft"}), null],
  ["Ctrl+A", ({fire}) => keyboard({fire}, {key:"a", ctrlKey: true}), m => m.text === "translate"],
  ["Shift+End", ({fire}) => keyboard({fire}, {key:"End", shiftKey:true}), m => m.text === "translate"],
  ["Shift+click", ({fire}) => release({fire}, {shiftKey: true, clientX: 6}), m => m.text === "translate"],
  ["repeated Shift+arrow", ({fire, selection, advance}) => {
    keyboard({fire}); advance(20); selection.value = "translated"; keyboard({fire});
  }, m => m.text === "translated"]
];

function run(file) {
  const script = new vm.Script(fs.readFileSync(file, "utf8"));
  const results = scenarios.map(([name, scenario, predicate]) => {
    const messages = replay(script, scenario);
    const ok = predicate ? messages.length === 1 && !!predicate(messages[0]) : messages.length === 0;
    return {name, ok, messages: messages.length, dispatchMs: messages[0]?.time};
  });
  return {passed: results.filter(r => r.ok).length, total: results.length, results};
}
const before = process.argv[2] ? run(process.argv[2]) : undefined;
const after = run(path.join(__dirname, "../browser-extension/content.js"));
console.log(JSON.stringify({before, after}, null, 2));
assert.equal(after.passed, after.total);
