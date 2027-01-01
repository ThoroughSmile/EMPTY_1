"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const source = fs.readFileSync(__dirname + "/content.js", "utf8");

const messages = [];
const sent = [];
const intervals = [];
const listeners = {};
const timers = [];
const statusNodes = [];
let observerCallback = null;
let generating = true;
let sendClicks = 0;
let returnedAssistantPlaceholder = null;
let nextTimerId = 0;

function message(role, text) {
  return {
    innerText: text || "",
    textContent: text || "",
    isConnected: true,
    getAttribute(name) {
      return name === "data-message-author-role" ? role : null;
    }
  };
}

const body = {
  appendChild(node) {
    node.isConnected = true;
    statusNodes.push(node);
  }
};

const composer = {
  innerText: "",
  textContent: "",
  value: "",
  disabled: false,
  focus() {},
  contains(node) { return node === this; },
  getAttribute(name) {
    if (name === "contenteditable") return "true";
    return null;
  },
  dispatchEvent() {}
};

const sendButton = {
  disabled: false,
  getAttribute(name) {
    if (name === "data-testid") return "send-button";
    if (name === "aria-label") return "Send message";
    return null;
  },
  closest(selector) { return selector === "button" ? this : null; },
  click() {
    sendClicks++;
    for (const callback of listeners.click || []) callback({ target: this });
    // A real submit button also dispatches the form submit event during activation.
    const composerForm = { contains(node) { return node === composer; } };
    for (const callback of listeners.submit || []) callback({ target: composerForm });
    const submittedText = composer.innerText || composer.textContent || "";
    messages.push(message("user", submittedText));
    // A distinct user bubble may appear before the confirmation poll. Verify
    // that the returned result was inserted, not merely that the newest user
    // message happened to contain the result marker.
    if (sendClicks === 1) {
      messages.push(message("user", "A separate later user bubble"));
      returnedAssistantPlaceholder = message("assistant", "");
      messages.push(returnedAssistantPlaceholder);
    }
    composer.innerText = "";
    composer.textContent = "";
    if (observerCallback) observerCallback();
  }
};

const stopButton = {
  disabled: false,
  getAttribute(name) {
    if (name === "data-testid") return "stop-button";
    if (name === "aria-label") return "Stop generating";
    return null;
  }
};

const document = {
  body,
  documentElement: {},
  createElement() {
    return {
      id: "",
      style: {},
      isConnected: true,
      setAttribute() {},
      textContent: "",
      remove() { this.isConnected = false; this.removed = true; }
    };
  },
  querySelector(selector) {
    if (selector === '[data-testid="stop-button"]') return generating ? stopButton : null;
    if (selector === '[data-testid="prompt-textarea"]' ||
        selector === '[contenteditable="true"][data-testid="prompt-textarea"]' ||
        selector === '[contenteditable="true"][role="textbox"]' ||
        selector === '[contenteditable="true"]') return composer;
    if (selector === '[data-testid="send-button"]') return sendButton;
    return null;
  },
  querySelectorAll(selector) {
    if (selector === "[data-message-author-role]") return messages;
    if (selector === '[data-message-author-role="user"]')
      return messages.filter(node => node.getAttribute("data-message-author-role") === "user");
    if (selector === "button") return generating ? [sendButton, stopButton] : [sendButton];
    return [];
  },
  addEventListener(name, callback) {
    (listeners[name] ||= []).push(callback);
  },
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

const window = {
  setInterval(callback) {
    intervals.push(callback);
    return intervals.length;
  }
};

const chrome = {
  runtime: {
    lastError: null,
    sendMessage(request, callback) {
      sent.push(request);
      if (request.type === "EMPTY1_HEALTHCHECK") {
        callback({ ok: true, content: "ready" });
      } else if (request.type === "EMPTY1_DIAGNOSTIC") {
        callback({ ok: true });
      } else if (request.type === "EMPTY1_TOOL") {
        callback({
          ok: true,
          action: "read",
          path: request.command.path,
          content: "actual local file contents",
          sizeBytes: 28
        });
      }
    }
  }
};

const context = {
  window,
  document,
  chrome,
  location: { href: "https://chatgpt.com/c/result-test" },
  MutationObserver: FakeMutationObserver,
  console: { info() {}, error() {} },
  Date,
  URL,
  InputEvent: FakeInputEvent,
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

function flushTimers(maxCallbacks = 100) {
  let executed = 0;
  while (timers.length && executed < maxCallbacks) {
    const timer = timers.shift();
    if (!timer.cancelled) {
      timer.callback();
      executed++;
    }
  }
  assert.ok(executed < maxCallbacks, "Timer queue did not settle; possible result-delivery retry loop.");
}

messages.push(message("user", "Old page prompt"));
messages.push(message("assistant", "Old response"));

vm.runInNewContext(source, context, { filename: "content.js" });
assert.ok(sent.some(item => item.type === "EMPTY1_HEALTHCHECK"),
  "The bridge should issue its native-host health check.");
assert.equal(statusNodes.length, 1);

composer.innerText = "Read D:\\AI\\notes.txt";
composer.textContent = composer.innerText;
listeners.click[0]({ target: sendButton });
messages.push(message("user", "Read D:\\AI\\notes.txt"));
composer.innerText = "";
composer.textContent = "";
intervals[0]();

const assistant = message("assistant",
  '[[EMPTY1_TOOL {"action":"read","path":"D:\\\\AI\\\\notes.txt"}]]');
messages.push(assistant);
intervals[0]();

assert.equal(sent.filter(item => item.type === "EMPTY1_TOOL").length, 1,
  "The genuine submitted assistant marker must invoke the native host.");
assert.equal(sendClicks, 0,
  "EMPTY1 must not send a tool result while ChatGPT is still generating.");
const armedBeforeResultDelivery = sent.filter(item =>
  item.type === "EMPTY1_DIAGNOSTIC" && item.event === "submission_armed").length;
assert.equal(armedBeforeResultDelivery, 1,
  "The real user Send event should arm exactly one pending submission.");

generating = false;
flushTimers();

const users = messages.filter(node => node.getAttribute("data-message-author-role") === "user");
assert.equal(sendClicks, 1, "The result should be sent exactly once after ChatGPT becomes ready.");
assert.equal(users.length, 4, "The conversation should contain the original prompt, returned tool result, and later user bubble.");
const returned = users[2].innerText || users[2].textContent;
assert.ok(returned.includes("[EMPTY1 TOOL RESULT]"));
assert.ok(returned.includes("actual local file contents"));
const completedToast = statusNodes.find(node =>
  node.textContent.includes("confirmed in the conversation"));
assert.ok(completedToast,
  "A successful result delivery should be reflected in the status toast.");
assert.equal(completedToast.isConnected, false,
  "The successful status toast must remove itself instead of covering the chat indefinitely.");
assert.equal(composer.innerText, "", "The result should not remain stuck in the composer.");
const armedAfterResultDelivery = sent.filter(item =>
  item.type === "EMPTY1_DIAGNOSTIC" && item.event === "submission_armed").length;
assert.equal(armedAfterResultDelivery, armedBeforeResultDelivery,
  "EMPTY1's automated result click and form submit must not arm a phantom user submission.");
assert.ok(sent.some(item =>
  item.type === "EMPTY1_DIAGNOSTIC" && item.event === "automated_result_send_ignored"),
  "The diagnostic log should record that the automated result click was intentionally ignored.");

// The result bubble becomes a trusted continuation turn after delivery confirmation.
// ChatGPT may insert an assistant placeholder before confirmation, then populate it later.
assert.ok(returnedAssistantPlaceholder,
  "The fixture should insert an assistant placeholder before result confirmation.");
returnedAssistantPlaceholder.innerText =
  '[[EMPTY1_TOOL {"action":"read","path":"D:\\\\AI\\\\next-step.txt"}]]';
returnedAssistantPlaceholder.textContent = returnedAssistantPlaceholder.innerText;
intervals[0]();
assert.equal(sent.filter(item => item.type === "EMPTY1_TOOL").length, 2,
  "A response placeholder inserted before result confirmation must remain eligible for chained tool calls.");
assert.equal(sent.filter(item => item.type === "EMPTY1_TOOL")[1].command.path,
  "D:\\AI\\next-step.txt");

// A genuine form submission must still create a pending user submission.
const armedBeforeHumanFormSubmit = sent.filter(item =>
  item.type === "EMPTY1_DIAGNOSTIC" && item.event === "submission_armed").length;
composer.innerText = "A genuine user form submission";
composer.textContent = composer.innerText;
listeners.submit[0]({ target: { contains(node) { return node === composer; } } });
const armedAfterHumanFormSubmit = sent.filter(item =>
  item.type === "EMPTY1_DIAGNOSTIC" && item.event === "submission_armed").length;
assert.equal(armedAfterHumanFormSubmit, armedBeforeHumanFormSubmit + 1,
  "A genuine user form submission must still arm normal message matching.");

console.log("EMPTY1 result delivery, automated-send suppression, human-send matching, continuation turns, and chained tool requests pass.");
