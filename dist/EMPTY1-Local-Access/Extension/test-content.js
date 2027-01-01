"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(__dirname + "/content.js", "utf8");
const sent = [];
const intervals = [];
const listeners = {};
const users = [];
const assistants = [];
const body = { appendChild() {} };

const document = {
  body,
  documentElement: {},
  getElementById() { return null; },
  createElement() { return { style: {}, remove() {}, textContent: "", id: "" }; },
  querySelector() { return null; },
  querySelectorAll(selector) {
    if (selector.includes("data-message-author-role") && selector.includes("assistant")) return assistants;
    if (selector.includes("data-message-author-role") && selector.includes("user")) return users;
    if (selector.includes("button")) return [];
    return [];
  },
  addEventListener(type, callback) {
    (listeners[type] ||= []).push(callback);
  },
  execCommand() {},
};
class FakeMutationObserver {
  constructor(callback) { this.callback = callback; }
  observe() {}
}
const window = { setInterval(callback) { intervals.push(callback); return intervals.length; } };
const chrome = {
  runtime: {
    lastError: null,
    sendMessage(message) { sent.push(message); },
  },
};
const context = {
  window, document, chrome,
  location: { href: "https://chatgpt.com/c/test" },
  MutationObserver: FakeMutationObserver,
  console: { info() {}, error() {} },
  setTimeout() { return 1; },
  HTMLTextAreaElement: class {},
};
vm.runInNewContext(source, context, { filename: "content.js" });
assert.equal(intervals.length, 1, "Assistant message scanner should be scheduled");

function fire(type, event) {
  for (const listener of listeners[type] || []) listener(event);
}

const oldUser = { innerText: "previous request" };
const oldAssistant = { innerText: '[[EMPTY1_READ D:\\old\\file.txt]]' };
users.push(oldUser);
assistants.push(oldAssistant);
intervals[0]();
assert.equal(sent.length, 0, "Old conversation markers must never run after load");

// Reproduce both timing races: an assistant placeholder appears before the new
// user node, and that user node is first inserted with empty text.
fire("submit", { target: { querySelector() { return {}; } } });
const earlyPlaceholder = { innerText: "" };
assistants.push(earlyPlaceholder);
intervals[0]();
const newUser = { innerText: "" };
users.push(newUser);
intervals[0]();
newUser.innerText = "Please read the source file now.";
intervals[0]();
earlyPlaceholder.innerText = '[[EMPTY1_TOOL {"action":"read","path":"D:\\\\AI\\\\model_playground\\\\bot.py.txt"}]]';
intervals[0]();
assert.equal(sent.length, 1, "A marker in an early assistant placeholder must run after an initially empty user node is detected");
assert.equal(sent[0].type, "EMPTY1_TOOL");
assert.equal(sent[0].command.action, "read");
assert.equal(sent[0].command.path, "D:\\AI\\model_playground\\bot.py.txt");

intervals[0]();
assert.equal(sent.length, 1, "The same response marker must not execute twice");

// Keyboard Enter is supported when ChatGPT sends without a form submit event.
fire("keydown", {
  key: "Enter", shiftKey: false, isComposing: false,
  target: { closest() { return {}; } }
});
const nextUser = { innerText: "Read the log range." };
users.push(nextUser);
const reasoningMessage = { innerText: "Working through the request." };
const nextAssistant = { innerText: '[[EMPTY1_READ D:\\AI\\logs\\latest.log :: 20-40]]' };
assistants.push(reasoningMessage, nextAssistant);
intervals[0]();
assert.equal(sent.length, 2, "A later assistant message in the same turn must be scanned");
assert.equal(sent[1].command.action, "read");
assert.equal(sent[1].command.path, "D:\\AI\\logs\\latest.log");
assert.equal(sent[1].command.startLine, 20);
assert.equal(sent[1].command.endLine, 40);

console.log("EMPTY1 current-turn tool request tests passed.");