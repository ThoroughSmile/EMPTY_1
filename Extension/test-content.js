"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(__dirname + "/content.js", "utf8");
const sent = [];
const intervals = [];
const messages = [];
const body = { appendChild() {} };

function message(role, text) {
  return {
    innerText: text,
    textContent: text,
    getAttribute(name) {
      return name === "data-message-author-role" ? role : null;
    }
  };
}

const document = {
  body,
  documentElement: {},
  getElementById() { return null; },
  createElement() { return { style: {}, remove() {}, textContent: "", id: "" }; },
  querySelector() { return null; },
  querySelectorAll(selector) {
    if (selector === '[data-message-author-role]') return messages;
    if (selector === "button") return [];
    return [];
  },
  execCommand() { return false; },
  addEventListener() {},
};
class FakeMutationObserver {
  constructor(callback) { this.callback = callback; }
  observe() {}
}
const window = { setInterval(callback) { intervals.push(callback); return intervals.length; } };
const chrome = {
  runtime: {
    lastError: null,
    sendMessage(request) { sent.push(request); },
  },
};
const context = {
  window, document, chrome,
  location: { href: "https://chatgpt.com/c/test" },
  MutationObserver: FakeMutationObserver,
  console: { info() {}, error() {} },
  setTimeout() { return 1; },
  Date,
  InputEvent: class {},
  HTMLTextAreaElement: class {},
};
vm.runInNewContext(source, context, { filename: "content.js" });
assert.equal(intervals.length, 1, "Message scanner should be scheduled");

messages.push(
  message("user", "old request"),
  message("assistant", 'Old marker [[EMPTY1_READ D:\\old\\file.txt]]')
);
intervals[0]();
assert.equal(sent.length, 0, "Old conversation markers must never run after load");

// The new user node is initially empty. No button, form, or keyboard event is fired.
const newUser = message("user", "");
messages.push(newUser);
intervals[0]();
newUser.innerText = "Please read the source file now.";
newUser.textContent = newUser.innerText;

// ChatGPT creates an empty assistant response node after the user node, then streams
// its marker into the same node. The detector must not require synchronous text.
const assistant = message("assistant", "");
messages.push(assistant);
intervals[0]();
assistant.innerText = '[[EMPTY1_TOOL {"action":"read","path":"D:\\\\AI\\\\model_playground\\\\bot.py.txt"}]]';
assistant.textContent = assistant.innerText;
intervals[0]();
assert.equal(sent.length, 1, "A streamed marker in a new assistant message must run");
assert.equal(sent[0].type, "EMPTY1_TOOL");
assert.equal(sent[0].command.action, "read");
assert.equal(sent[0].command.path, "D:\\AI\\model_playground\\bot.py.txt");

intervals[0]();
assert.equal(sent.length, 1, "The same marker must not execute twice");

// Old history inserted above the active user turn must not be executed.
messages.splice(0, 0, message("user", "lazy-loaded old history"), message("assistant", '[[EMPTY1_READ D:\\old\\again.txt]]'));
intervals[0]();
assert.equal(sent.length, 1, "Lazy-loaded history above the active turn must be ignored");

// A later user message and a second assistant message must work without special UI events.
const nextUser = message("user", "");
messages.push(nextUser);
intervals[0]();
const nextAssistant = message("assistant", '[[EMPTY1_READ D:\\AI\\logs\\latest.log :: 20-40]]');
messages.push(nextAssistant);
intervals[0]();
assert.equal(sent.length, 2, "A later turn must also be detected without relying on send events");
assert.equal(sent[1].command.action, "read");
assert.equal(sent[1].command.path, "D:\\AI\\logs\\latest.log");
assert.equal(sent[1].command.startLine, 20);
assert.equal(sent[1].command.endLine, 40);

console.log("EMPTY1 current-turn tool request tests passed.");