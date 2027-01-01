"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const source = fs.readFileSync(__dirname + "/content.js", "utf8");

function runScenario(unitAttribute, includeUserBubble) {
  const messages = [], sent = [], intervals = [], listeners = {}, timers = [];
  let observerCallback = null, generating = true, sendClicks = 0, nextTimerId = 0;
  const composer = {
    innerText: "", textContent: "", value: "", disabled: false,
    getAttribute(name) { return name === "contenteditable" ? "true" : null; },
    focus() {}, dispatchEvent() {},
    contains(node) { return node === this; },
    closest() { return null; }
  };
  const stopButton = {
    getAttribute(name) {
      if (name === "data-testid") return "stop-button";
      if (name === "aria-label") return "Stop streaming";
      return null;
    }
  };
  const sendButton = {
    disabled: false,
    getAttribute(name) {
      if (name === "aria-label") return "Send prompt";
      if (name === "data-testid") return "composer-submit-button";
      return null;
    },
    closest(selector) { return selector.includes("button") ? this : null; },
    click() {
      sendClicks++;
      for (const callback of listeners.click || []) callback({ target: this });
      const text = composer.innerText || composer.textContent || "";
      messages.push(modernMessage("user", text));
      composer.innerText = "";
      composer.textContent = "";
      if (observerCallback) observerCallback();
    }
  };
  function modernMessage(role, text) {
    return {
      innerText: text || "", textContent: text || "", isConnected: true,
      getAttribute(name) {
        if (name === unitAttribute) return `fallback-turn-0:0:${role}`;
        if (name === "data-user-message-bubble" && includeUserBubble && role === "user") return "true";
        if (name === "data-markdown-text-style" && role === "assistant") return "assistant-message";
        return null;
      },
      matches(selector) {
        return selector === '[data-user-message-bubble="true"]' &&
          includeUserBubble && role === "user";
      },
      querySelector() { return null; },
      closest() { return null; }
    };
  }
  const document = {
    body: { appendChild(node) { node.isConnected = true; } },
    documentElement: {},
    createElement() {
      return { id: "", style: {}, isConnected: true, setAttribute() {}, remove() { this.isConnected = false; } };
    },
    querySelector(selector) {
      if (selector === "#prompt-textarea") return composer;
      if (selector === '[data-testid="stop-button"]') return generating ? stopButton : null;
      if (selector === '[data-testid="send-button"]') return null;
      if (selector === 'button[aria-label="Send prompt"]') return sendButton;
      if (selector === 'button[aria-label="Send message"]' || selector === 'button[aria-label="Send"]') return null;
      return null;
    },
    querySelectorAll(selector) {
      if (selector === '[data-message-author-role]') return [];
      if (selector === '[data-user-message-bubble="true"]')
        return messages.filter(node => node.getAttribute("data-user-message-bubble") === "true");
      if (selector.includes('data-chatgpt-search-unit-key$=":user"') ||
          selector.includes('data-content-search-unit-key$=":user"'))
        return messages.filter(node => node.getAttribute(unitAttribute)?.endsWith(":user"));
      if (selector.includes('data-chatgpt-search-unit-key$=":assistant"') ||
          selector.includes('data-content-search-unit-key$=":assistant"'))
        return messages.filter(node => node.getAttribute(unitAttribute)?.endsWith(":assistant"));
      if (selector === '[data-markdown-text-style="assistant-message"]')
        return messages.filter(node => node.getAttribute("data-markdown-text-style") === "assistant-message");
      if (selector.includes("button")) return [sendButton, stopButton];
      return [];
    },
    addEventListener(name, callback) { (listeners[name] ||= []).push(callback); },
    execCommand(command, showUI, text) {
      composer.innerText = text;
      composer.textContent = text;
      return true;
    }
  };
  class FakeMutationObserver {
    constructor(callback) { observerCallback = callback; }
    observe() {}
  }
  class FakeInputEvent {}
  const window = { setInterval(callback) { intervals.push(callback); return intervals.length; } };
  const chrome = { runtime: {
    lastError: null,
    sendMessage(request, callback) {
      sent.push(request);
      if (request.type === "EMPTY1_HEALTHCHECK")
        callback({ ok: true, content: "ready" });
      else callback({
        ok: true, action: "read", path: request.command.path,
        content: "modern-layout native result", sizeBytes: 31
      });
    }
  }};
  const context = {
    window, document, chrome,
    location: { href: "https://chatgpt.com/c/modern-dom-result" },
    MutationObserver: FakeMutationObserver,
    console: { info() {}, error() {} },
    URL, Date, InputEvent: FakeInputEvent,
    HTMLTextAreaElement: class {},
    setTimeout(callback, delay) {
      const id = ++nextTimerId;
      timers.push({ id, callback, delay, cancelled: false });
      return id;
    },
    clearTimeout(id) {
      const timer = timers.find(item => item.id === id);
      if (timer) timer.cancelled = true;
    }
  };
  function flushTimers(limit = 100) {
    let count = 0;
    while (timers.length && count < limit) {
      const timer = timers.shift();
      if (!timer.cancelled) {
        timer.callback();
        count++;
      }
    }
    assert.ok(count < limit, "Modern-layout result delivery timer loop did not settle.");
  }

  vm.runInNewContext(source, context, { filename: "content.js" });
  composer.innerText = "Read the modern layout test file";
  composer.textContent = composer.innerText;
  listeners.click[0]({ target: sendButton });
  messages.push(modernMessage("user", "Read the modern layout test file"));
  composer.innerText = "";
  composer.textContent = "";
  intervals[0]();
  messages.push(modernMessage("assistant",
    '[[EMPTY1_TOOL {"action":"read","path":"C:\\\\EMPTY1\\\\modern.txt"}]]'));
  intervals[0]();

  assert.equal(sent.filter(item => item.type === "EMPTY1_TOOL").length, 1,
    "The modern ChatGPT assistant turn should dispatch exactly one tool marker.");
  assert.equal(sent.find(item => item.type === "EMPTY1_TOOL").command.path, "C:\\EMPTY1\\modern.txt");

  generating = false;
  flushTimers();

  const returned = messages.find(node => {
    const userBubble = node.getAttribute("data-user-message-bubble") === "true";
    const userUnit = node.getAttribute(unitAttribute)?.endsWith(":user");
    return (userBubble || userUnit) &&
      (node.innerText || node.textContent).includes("[EMPTY1 TOOL RESULT]");
  });
  assert.ok(returned, "The native result must be sent and confirmed using the modern user bubble.");
  assert.ok((returned.innerText || returned.textContent).includes("modern-layout native result"),
    "The modern user message must contain the actual response returned by the local host.");
  assert.equal(sendClicks, 1, "The result should be submitted once using the Send prompt control.");
}

runScenario("data-chatgpt-search-unit-key", true);
runScenario("data-content-search-unit-key", false);
console.log("EMPTY1 modern ChatGPT DOM detection and result delivery tests pass.");
