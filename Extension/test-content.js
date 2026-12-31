"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(__dirname + "/content.js", "utf8");
const sent = [];
const logs = [];
const intervals = [];
const body = {
  innerText: "Existing conversation text",
  appendChild() {},
};
const document = {
  body,
  documentElement: {},
  getElementById() { return null; },
  createElement() {
    return { style: {}, remove() {}, textContent: "", id: "" };
  },
  querySelector() { return null; },
  querySelectorAll() { return []; },
};
class FakeMutationObserver {
  constructor(callback) { this.callback = callback; }
  observe() {}
}
const window = {
  setInterval(callback) { intervals.push(callback); return intervals.length; },
};
const chrome = {
  runtime: {
    lastError: null,
    sendMessage(message) { sent.push(message); },
  },
};
const context = {
  window,
  document,
  location: { href: "https://chatgpt.com/c/test" },
  chrome,
  MutationObserver: FakeMutationObserver,
  console: {
    info(...args) { logs.push(["info", ...args]); },
    error(...args) { logs.push(["error", ...args]); },
  },
  setTimeout() { return 1; },
};
vm.runInNewContext(source, context, { filename: "content.js" });
assert.equal(intervals.length, 1, "Conversation scanner should be scheduled");

// Existing commands must not replay when the extension is loaded.
body.innerText += "\n[[EMPTY1_READ D:\\old\\file.txt]]";
intervals[0]();
assert.equal(sent.length, 0, "Old conversation commands must be ignored");

// A new marker must be detected even without assistant-message attributes.
body.innerText += "\n[[EMPTY1_READ D:\\AI\\model_playground\\bot.py.txt]]";
intervals[0]();
assert.equal(sent.length, 1, "A newly appearing body-level marker must be detected");
assert.equal(sent[0].path, "D:\\AI\\model_playground\\bot.py.txt");
assert.equal(sent[0].type, "EMPTY1_READ_FILE");

// Repeating the same path later in the conversation must still work.
body.innerText += "\n[[EMPTY1_READ D:\\AI\\model_playground\\bot.py.txt]]";
intervals[0]();
assert.equal(sent.length, 2, "Repeated requests for the same path must be detected");

// Line ranges must remain supported.
body.innerText += "\n[[EMPTY1_READ D:\\AI\\logs\\latest.log :: 20-40]]";
intervals[0]();
assert.equal(sent.length, 3);
assert.equal(sent[2].path, "D:\\AI\\logs\\latest.log");
assert.equal(sent[2].startLine, 20);
assert.equal(sent[2].endLine, 40);

console.log("EMPTY1 conversation marker detection tests passed.");
