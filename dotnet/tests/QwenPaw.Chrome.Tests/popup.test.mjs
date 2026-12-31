// Run with node --test. The popup and injected probe run against objects in memory.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { runInNewContext } from "node:vm";

const script = readFileSync(new URL("../../src/QwenPaw.Chrome/Extension/popup.js", import.meta.url), "utf8");
const id = "npejjopeglmnjlelheimgckbdajfphog";
const origin = "https://docs.example.org";
const documentId = "15C3AB3F46CC4830996C173C9135EEC9";
const sessionId = "a".repeat(32);
const identity = { sessionId, commandId: "b".repeat(32), commandFingerprint: "c".repeat(64) };
const tick = () => new Promise(resolve => setImmediate(resolve));

function event() {
  const handlers = [];
  return {
    addListener(fn) { handlers.push(fn); },
    emit(...args) { for (const fn of handlers) fn(...args); }
  };
}

async function fixture() {
  const listeners = new Map();
  const elements = new Map();
  const ui = key => {
    if (!elements.has(key)) {
      elements.set(key, {
        hidden: true, disabled: false, value: "", textContent: "",
        addEventListener(type, fn) { listeners.set(key + type, fn); }
      });
    }
    return elements.get(key);
  };
  const page = {
    visible: true, editable: false, form: false, onScreen: true, hidden: false,
    selection: "A short selection", scrolls: [], messages: [], closed: false, focused: true
  };
  const tab = { id: 17, windowId: 23, active: true, url: origin + "/private?query=never-send", status: "complete" };
  const port = {
    onMessage: event(), onDisconnect: event(),
    postMessage(frame) { page.messages.push(structuredClone(frame)); },
    disconnect() { page.closed = true; }
  };
  const chrome = {
    tabs: {
      query: async () => [tab], get: async () => tab,
      onActivated: event(), onRemoved: event(), onDetached: event(), onReplaced: event(), onUpdated: event()
    },
    windows: { get: async () => ({ focused: page.focused }), onFocusChanged: event() },
    runtime: { id, connectNative(name) { assert.equal(name, "com.qwenpaw.visible"); return port; } },
    scripting: {
      async executeScript({ target, world, func, args }) {
        assert.equal(target.tabId, tab.id);
        assert.equal(world, "ISOLATED");
        if (args[0] !== "bind") assert.equal(target.documentIds[0], documentId);
        return [{ documentId, frameId: 0, result: func(...args) }];
      }
    }
  };
  const block = {
    get isContentEditable() { return page.editable; },
    closest(selector) { return selector.startsWith("p,") ? this : page.form ? this : null; },
    contains(other) { return this === other; }
  };
  const node = { nodeType: 3, parentElement: block };
  const range = {
    startContainer: node, endContainer: node, startOffset: 0, get endOffset() { return page.selection.length; },
    getClientRects() {
      return [{ left: 10, top: page.onScreen ? 10 : -1, bottom: 30, right: 100, width: 90, height: 20 }];
    },
    toString() { return page.selection; }
  };
  const watch = (key, fn) => {
    if (!listeners.has(key)) listeners.set(key, []);
    listeners.get(key).push(fn);
  };
  const window = {
    addEventListener: watch,
    navigation: { addEventListener: watch },
    getSelection: () => ({ rangeCount: 1, isCollapsed: false, getRangeAt: () => range }),
    scrollBy({ top }) { page.scrolls.push(top); }
  };
  window.top = window;
  const document = {
    get visibilityState() { return page.visible ? "visible" : "hidden"; },
    hasFocus: () => page.focused, getElementById: ui, addEventListener: watch,
    scrollingElement: { scrollHeight: 1600 }, elementFromPoint: () => block
  };
  const location = new URL(tab.url);
  runInNewContext(script, {
    document, window, chrome, URL, crypto, location, Node: { TEXT_NODE: 3 },
    getComputedStyle: () => ({ opacity: page.hidden ? "0" : "1", visibility: "visible", display: "block" }),
    innerWidth: 1200, innerHeight: 800, scrollY: 400,
    setTimeout() { return 1; }, clearTimeout() {}
  });
  const click = async (name, trusted = true) => {
    await listeners.get(name + "click")({ isTrusted: trusted });
    await tick();
  };
  const receive = async frame => { port.onMessage.emit(frame); await tick(); };
  await tick();
  ui("code").value = "z".repeat(43);
  await click("pair");
  assert.equal(page.messages[0].type, "hello");
  assert.equal(ui("code").value, "");
  assert.equal(page.messages[0].origin, origin);
  assert.doesNotMatch(JSON.stringify(page.messages), /never-send/);
  const target = { tabId: tab.id, origin, documentId };
  await receive({
    ...target, type: "hello_ack", protocolVersion: 2, entryId: id, sessionId,
    expiresAt: Date.now() + 600000, status: "ok"
  });
  assert.equal(page.closed, false);
  assert.match(ui("label").textContent, /17/);
  assert.equal(ui("origin").textContent, origin);
  const execute = (action, changes = {}) => receive({
    jsonrpc: "2.0", method: "command.execute", id: identity.commandId,
    params: {
      ...identity, commandType: "VISIBLE", payload: { ...target, action, ...changes },
      dispatchContext: { expiresAt: Date.now() + 45000 }
    }
  });
  const commit = () => receive({
    jsonrpc: "2.0", method: "command.commit", id: identity.commandId,
    params: { ...identity, commitId: "d".repeat(32) }
  });
  const fire = name => { for (const fn of listeners.get(name)) fn(); };
  return { page, ui, port, tab, chrome, location, click, execute, commit, fire };
}

test("scroll only after a trusted click and the matching live commit", async () => {
  const f = await fixture();
  await f.execute("scroll_down");
  assert.match(f.ui("action").textContent, /down/);
  assert.equal(f.ui("request").hidden, false);
  assert.equal(f.page.messages.length, 1);
  assert.equal(f.page.scrolls.length, 0);
  await f.click("allow");
  assert.equal(f.page.messages[1].method, "command.approve");
  assert.equal(f.page.scrolls.length, 0);
  await f.commit();
  assert.deepEqual(f.page.scrolls, [480]);
  const receipt = f.page.messages[2].result.receipt;
  assert.equal(receipt.state, "COMPLETED");
  assert.equal(receipt.result.status, "approved");
  assert.equal(receipt.result.value.percent, 50);
  await f.execute("scroll_down");
  assert.equal(f.page.closed, true);
  assert.deepEqual(f.page.scrolls, [480]);
});

test("decline sends a terminal result without doing anything to the page", async () => {
  const f = await fixture();
  await f.execute("scroll_up");
  await f.click("deny");
  assert.equal(f.page.messages[1].result.receipt.result.status, "declined");
  assert.equal(f.page.scrolls.length, 0);
});

test("the selected text remains local until approval and an exact recheck", async () => {
  const f = await fixture();
  await f.execute("read_selection");
  assert.equal(f.ui("preview").textContent, f.page.selection);
  await f.click("allow");
  assert.doesNotMatch(JSON.stringify(f.page.messages), /short selection/);
  await f.commit();
  assert.equal(f.page.messages[2].result.receipt.result.value.text, f.page.selection);
  assert.equal(f.ui("preview").textContent, "");
});

test("selection changes during review revoke the grant", async () => {
  const f = await fixture();
  await f.execute("read_selection");
  await f.click("allow");
  f.page.selection = "Different selection";
  await f.commit();
  assert.equal(f.page.closed, true);
  assert.equal(f.page.messages.length, 2);
});

for (const [label, change] of Object.entries({
  editable: f => { f.page.editable = true; },
  form: f => { f.page.form = true; },
  invisible: f => { f.page.hidden = true; },
  offscreen: f => { f.page.onScreen = false; },
  secret: f => { f.page.selection = "Password hint"; },
  code: f => { f.page.selection = "Your code is 123456"; },
  oversize: f => { f.page.selection = "x".repeat(1025); }
})) test("no selection access for " + label, async () => {
  const f = await fixture();
  change(f);
  await f.execute("read_selection");
  assert.equal(f.ui("allow").disabled, true);
  assert.equal(f.ui("preview").textContent, "");
  assert.equal(f.page.messages.length, 1);
});

for (const [label, lose] of Object.entries({
  background: f => { f.tab.active = false; },
  closed: f => f.chrome.tabs.onRemoved.emit(17),
  hidden: f => f.fire("visibilitychange"),
  blur: f => f.fire("blur"),
  sameDocument: f => f.fire("popstate"),
  navigation: f => f.chrome.tabs.onUpdated.emit(17, { status: "loading" }),
  newPath: f => { f.location.href = origin + "/another"; },
  focus: f => f.chrome.windows.onFocusChanged.emit(-1),
  windowChange: f => f.chrome.tabs.onActivated.emit({ windowId: 23, tabId: 18 }),
  disconnect: f => f.port.onDisconnect.emit()
})) test("a pending action is revoked on " + label, async () => {
  const f = await fixture();
  await f.execute("scroll_up");
  await f.click("allow");
  lose(f);
  await f.commit();
  assert.equal(f.page.closed, true);
  assert.equal(f.page.scrolls.length, 0);
});

for (const [label, changes] of Object.entries({
  script: { action: "evaluate" }, tab: { tabId: 18 }, origin: { origin: "https://other.example.org" },
  document: { documentId: "other" }, prototype: { action: "constructor" }
})) test("reject a request targeting another " + label, async () => {
  const f = await fixture();
  await f.execute("scroll_up", changes);
  assert.equal(f.page.closed, true);
  assert.equal(f.page.scrolls.length, 0);
});

for (const trusted of [true, false]) test("ignore a commit without trusted approval " + trusted, async () => {
  const f = await fixture();
  await f.execute("scroll_up");
  if (!trusted) await f.click("allow", false);
  await f.commit();
  assert.equal(f.page.closed, true);
  assert.equal(f.page.scrolls.length, 0);
});
