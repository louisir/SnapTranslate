// Run with node --test tests/browser-selection.test.cjs. No browser or local server is needed.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const script = new vm.Script(
  fs.readFileSync(path.join(__dirname, "../browser-extension/content.js"), "utf8")
);

class HTMLInputElement {
  nodeType = 1;
  type = "text";
  autocomplete = "";
  selectionStart = 2;
  selectionEnd = 7;
  value = "a short sentence";
  getBoundingClientRect() {
    return { left: 2, top: 3, right: 9, bottom: 10 };
  }
}

class HTMLTextAreaElement {}

function capture(target, activeElement = target, focused = true) {
  const messages = [];
  const listeners = {};
  let pending;
  let domReads = 0;
  const context = vm.createContext({
    HTMLInputElement,
    HTMLTextAreaElement,
    Node: { ELEMENT_NODE: 1 },
    document: {
      activeElement,
      hasFocus() { return focused; },
      addEventListener(name, handler) { listeners[name] = handler; }
    },
    window: {
      addEventListener(name, handler) { listeners[name] = handler; },
      clearTimeout() { pending = undefined; },
      setTimeout(callback) { pending = callback; },
      getSelection() {
        domReads++;
        return { isCollapsed: false, rangeCount: 0, toString: () => "page selection" };
      }
    },
    chrome: { runtime: { sendMessage(message) { messages.push(message); } } }
  });
  script.runInContext(context);
  const pointer = { target, isTrusted: true, button: 0, pointerId: 1, clientY: 10 };
  listeners.pointerdown({ ...pointer, clientX: 1 });
  listeners.pointerup({ ...pointer, screenX: 80, screenY: 50, clientX: 20 });
  pending?.();
  return { messages, domReads };
}

test("selected input substring is forwarded without surrounding text", () => {
  const { messages, domReads } = capture(new HTMLInputElement());
  assert.equal(domReads, 0);
  assert.equal(messages.length, 1);
  assert.equal(messages[0].text, "short");
  assert.equal(messages[0].rectLeft, 62);
  assert.equal(messages[0].rectBottom, 50);
});

test("plain page selections still use the DOM", () => {
  const { messages, domReads } = capture({ nodeType: 1 });
  assert.equal(domReads, 1);
  assert.equal(messages.length, 1);
  assert.equal(messages[0].text, "page selection");
});

test("an oversized control selection sends only a marker without reading the value", () => {
  const input = Object.assign(new HTMLInputElement(), {selectionStart: 0, selectionEnd: 12001});
  Object.defineProperty(input, "value", { get() { assert.fail("oversized value was read"); } });
  const { messages, domReads } = capture(input);
  assert.equal(domReads, 0);
  assert.equal(messages[0].tooLong, true);
  assert.equal(messages[0].text, "");
});

test("a delayed event from a background tab cannot select text", () => {
  const input = new HTMLInputElement();
  assert.deepEqual(capture(input, input, false), { messages: [], domReads: 0 });
});

for (const [name, attributes] of Object.entries({
  password: { type: "password" },
  revealedPassword: { autocomplete: "section-user current-password" },
  newPassword: { autocomplete: "new-password" },
  verificationCode: { autocomplete: "one-time-code" },
  creditCard: { autocomplete: "section-checkout cc-number" },
  securityCode: { autocomplete: "cc-csc" }
})) {
  test(name + " blocks direct, stale-event and DOM selection reads", () => {
    const protectedInput = Object.assign(new HTMLInputElement(), attributes);
    Object.defineProperty(protectedInput, "value", {
      get() { assert.fail("protected value was read"); }
    });
    const ordinary = new HTMLInputElement();
    const blocked = { messages: [], domReads: 0 };
    assert.deepEqual(capture(protectedInput), blocked);
    assert.deepEqual(capture(protectedInput, ordinary), blocked);
    assert.deepEqual(capture(ordinary, protectedInput), blocked);
    assert.deepEqual(capture(ordinary, { shadowRoot: { activeElement: protectedInput } }), blocked);
  });
}
