"use strict";

const byId = id => document.getElementById(id);
const labels = Object.freeze({
  current_surface: "Share viewport width, height and reading progress.",
  scroll_up: "Scroll up by at most 480 pixels and share reading progress and viewport size.",
  scroll_down: "Scroll down by at most 480 pixels and share reading progress and viewport size.",
  read_selection: "Share only the selected text shown below."
});
const used = new Set();
const grant = crypto.randomUUID();
let target, port, session, pending, expiry, alarm;
let stopped = false;

function check(condition) {
  if (!condition) throw new Error("Share no longer valid");
}

function stop() {
  if (stopped) return;
  stopped = true;
  clearTimeout(alarm);
  if (pending) clearTimeout(pending.timer);
  pending = null;
  byId("code").value = "";
  byId("preview").textContent = "";
  byId("pairing").hidden = byId("request").hidden = byId("stop").hidden = true;
  byId("state").textContent = "Off";
  byId("notice").textContent = "No tab is shared. Reopen this popup and use a fresh desktop code.";
  port?.disconnect();
}

async function foreground() {
  check(!stopped && document.visibilityState === "visible" && document.hasFocus());
  const tab = await chrome.tabs.get(target.tabId);
  const win = await chrome.windows.get(target.windowId);
  check(!stopped && win.focused && tab.windowId === target.windowId && tab.active &&
    !tab.incognito && !tab.discarded && tab.status === "complete" && !tab.pendingUrl && tab.url === target.url);
}

// Chrome serializes this fixed function into the isolated world of the main document.
// Nothing in a request is parsed as code, markup, a URL or a selector.
function inspectDocument(action, origin, grant, deadline) {
  if (window !== window.top || document.visibilityState !== "visible" ||
      location.protocol !== "https:" || location.origin !== origin || Date.now() >= deadline) return null;
  if (action === "bind") {
    const state = { grant, url: location.href, valid: true };
    const revoke = () => { state.valid = false; };
    globalThis.qwenpawVisibleGrant = state;
    for (const event of ["pagehide", "popstate", "hashchange"])
      window.addEventListener(event, revoke, { once: true });
    document.addEventListener("visibilitychange", revoke, { once: true });
    window.navigation?.addEventListener("navigate", revoke, { once: true });
    return true;
  }
  const state = globalThis.qwenpawVisibleGrant;
  if (!state?.valid || state.grant !== grant || state.url !== location.href) return null;
  if (action === "check") return true;
  if (action === "read_selection") {
    const selection = window.getSelection();
    if (!selection || selection.rangeCount !== 1 || selection.isCollapsed) return null;
    const range = selection.getRangeAt(0);
    const node = range.startContainer;
    if (node !== range.endContainer || node.nodeType !== Node.TEXT_NODE ||
        range.endOffset - range.startOffset > 1024) return null;
    const block = node.parentElement;
    if (!block || block.isContentEditable || !block.closest("p,li,h1,h2,h3,h4,h5,h6,blockquote") ||
        block.closest("input,textarea,select,option,form,button,output,code,pre,script,style,[contenteditable],[role=textbox],[hidden],[aria-hidden=true]"))
      return null;
    for (let element = block; element; element = element.parentElement) {
      const style = getComputedStyle(element);
      if (style.visibility !== "visible" || style.opacity !== "1" || style.display === "none" ||
          style.webkitTextSecurity && style.webkitTextSecurity !== "none") return null;
    }
    const rects = Array.from(range.getClientRects());
    if (!rects.length || rects.some(r => r.width < 1 || r.height < 1 || r.left < 0 || r.top < 0 ||
        r.right > innerWidth || r.bottom > innerHeight ||
        !block.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)))) return null;
    const text = range.toString().trim();
    if (!text || /[\p{Cc}\p{Cf}]|[a-z0-9_+=/-]{24,}|\b\d{4,8}\b|password|passphrase|bearer|private key|access token|one.time code|验证码|密码/iu.test(text))
      return null;
    return { text };
  }
  if (action === "scroll_up" || action === "scroll_down") {
    const distance = Math.min(480, Math.max(1, Math.floor(innerHeight * 0.75)));
    window.scrollBy({ top: action === "scroll_up" ? -distance : distance, behavior: "instant" });
  } else if (action !== "current_surface") {
    return null;
  }
  const total = Math.max(0, document.scrollingElement.scrollHeight - innerHeight);
  const percent = total ? Math.max(0, Math.min(100, Math.round(100 * scrollY / total))) : 100;
  return { width: innerWidth, height: innerHeight, percent };
}

async function inspect(action, deadline) {
  await foreground();
  const destination = { tabId: target.tabId };
  if (target.documentId) destination.documentIds = [target.documentId];
  const frames = await chrome.scripting.executeScript({
    target: destination, world: "ISOLATED", func: inspectDocument, args: [action, target.origin, grant, deadline]
  });
  const result = frames[0];
  check(!stopped && frames.length === 1 && result.frameId === 0 && result.documentId &&
    (!target.documentId || target.documentId === result.documentId));
  target.documentId = result.documentId;
  return result.result;
}

async function choose() {
  const tabs = await chrome.tabs.query({ active: true, currentWindow: true });
  check(tabs.length === 1 && tabs[0].id > 0);
  const tab = tabs[0];
  const url = new URL(tab.url);
  check(url.protocol === "https:" && !url.port && !url.username && !url.password);
  target = { tabId: tab.id, windowId: tab.windowId, origin: url.origin, url: tab.url };
  await foreground();
  byId("label").textContent = "Share tab " + target.tabId;
  byId("origin").textContent = target.origin;
  byId("pairing").hidden = false;
  byId("notice").textContent = "Keep this popup open. Closing it, navigating or switching away ends the share.";
}

async function pair(event) {
  check(event.isTrusted && !port && !stopped && target);
  const code = byId("code").value.trim();
  if (!/^[A-Za-z0-9_-]{43}$/.test(code)) {
    byId("notice").textContent = "Paste the complete one-time code from QwenPaw.";
    return;
  }
  byId("code").value = "";
  byId("pairing").hidden = true;
  byId("state").textContent = "Pairing";
  byId("stop").hidden = false;
  check(await inspect("bind", Date.now() + 5000));
  port = chrome.runtime.connectNative("com.qwenpaw.visible");
  port.onDisconnect.addListener(() => { void chrome.runtime.lastError; stop(); });
  let queue = Promise.resolve();
  port.onMessage.addListener(frame => { queue = queue.then(() => receive(frame)).catch(stop); });
  port.postMessage({
    type: "hello", protocolVersion: 2, entryId: chrome.runtime.id, code,
    origin: target.origin, tabId: target.tabId, documentId: target.documentId
  });
  alarm = setTimeout(stop, 9000);
}

function idle(message) {
  clearTimeout(pending?.timer);
  pending = null;
  byId("preview").textContent = "";
  byId("request").hidden = true;
  byId("state").textContent = "Shared";
  byId("notice").textContent = message + " Keep this popup open to review each action.";
}

function receipt(result) {
  port.postMessage({
    jsonrpc: "2.0", id: pending.identity.commandId,
    result: { receipt: { ...pending.identity, state: "COMPLETED", result } }
  });
  idle(result.status === "declined" ? "Declined." : "Action completed.");
}

async function receive(frame) {
  check(!stopped);
  if (!session) {
    check(frame.type === "hello_ack" && frame.status === "ok" && frame.protocolVersion === 2 &&
      frame.entryId === chrome.runtime.id && frame.origin === target.origin && frame.tabId === target.tabId &&
      frame.documentId === target.documentId && /^[a-f0-9]{32}$/.test(frame.sessionId));
    session = frame.sessionId;
    expiry = frame.expiresAt;
    check(Number.isSafeInteger(expiry) && expiry > Date.now() && expiry <= Date.now() + 1800000);
    clearTimeout(alarm);
    alarm = setTimeout(stop, expiry - Date.now());
    idle("Paired with this desktop chat.");
    return;
  }
  const p = frame.params;
  check(frame.jsonrpc === "2.0" && frame.id === p.commandId && /^[a-f0-9]{32}$/.test(frame.id) &&
    p.sessionId === session && /^[a-f0-9]{64}$/.test(p.commandFingerprint) && Date.now() < expiry);
  if (frame.method === "command.execute") {
    const action = p.payload.action;
    const deadline = p.dispatchContext.expiresAt;
    check(!pending && !used.has(frame.id) && used.size < 256 && p.commandType === "VISIBLE" &&
      typeof action === "string" && Object.hasOwn(labels, action) &&
      p.payload.tabId === target.tabId && p.payload.documentId === target.documentId &&
      p.payload.origin === target.origin && Number.isSafeInteger(deadline) &&
      deadline > Date.now() && deadline <= Math.min(expiry, Date.now() + 90000));
    used.add(frame.id);
    const identity = { sessionId: session, commandId: frame.id, commandFingerprint: p.commandFingerprint };
    const selection = action === "read_selection";
    const preview = await inspect(selection ? action : "check", deadline);
    if (!selection) check(preview === true);
    pending = { identity, action, preview, deadline, timer: setTimeout(stop, deadline - Date.now()) };
    byId("state").textContent = "Review";
    byId("action").textContent = labels[action];
    byId("preview").hidden = byId("warning").hidden = !selection || !preview;
    byId("preview").textContent = selection && preview ? preview.text : "";
    byId("notice").textContent = preview ? "Approve only if this is the action you requested." :
      "No eligible visible selection. Decline this request.";
    byId("allow").disabled = !preview;
    byId("deny").disabled = false;
    byId("request").hidden = false;
    return;
  }
  check(frame.method === "command.commit" && pending?.approved && pending.identity.commandId === frame.id &&
    pending.identity.commandFingerprint === p.commandFingerprint && /^[a-f0-9]{32}$/.test(p.commitId) &&
    Date.now() < pending.deadline);
  const value = await inspect(pending.action, pending.deadline);
  check(value && (pending.action !== "read_selection" || value.text === pending.preview.text));
  receipt({ status: "approved", commitId: p.commitId, value });
}

async function decide(event, accept) {
  check(event.isTrusted && !stopped && pending && !pending.approved && Date.now() < pending.deadline);
  byId("allow").disabled = byId("deny").disabled = true;
  if (!accept) {
    receipt({ status: "declined" });
    return;
  }
  check(pending.preview);
  pending.approved = true;
  pending.deadline = Math.min(pending.deadline, Date.now() + 2500);
  clearTimeout(pending.timer);
  pending.timer = setTimeout(stop, pending.deadline - Date.now());
  await foreground();
  port.postMessage({ jsonrpc: "2.0", id: pending.identity.commandId, method: "command.approve", params: pending.identity });
}

byId("pair").addEventListener("click", event => pair(event).catch(stop));
byId("allow").addEventListener("click", event => decide(event, true).catch(stop));
byId("deny").addEventListener("click", event => decide(event, false).catch(stop));
byId("stop").addEventListener("click", stop);
window.addEventListener("blur", stop);
window.addEventListener("pagehide", stop);
document.addEventListener("visibilitychange", stop);
chrome.windows.onFocusChanged.addListener(id => { if (target && id !== target.windowId) stop(); });
chrome.tabs.onActivated.addListener(info => { if (target && info.windowId === target.windowId && info.tabId !== target.tabId) stop(); });
chrome.tabs.onRemoved.addListener(id => { if (id === target?.tabId) stop(); });
chrome.tabs.onDetached.addListener(id => { if (id === target?.tabId) stop(); });
chrome.tabs.onReplaced.addListener((_, id) => { if (id === target?.tabId) stop(); });
chrome.tabs.onUpdated.addListener((id, change) => {
  if (id === target?.tabId && (change.url !== undefined || change.status === "loading" || change.discarded)) stop();
});
choose().catch(stop);
