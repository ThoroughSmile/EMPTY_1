"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(__dirname + "/content.js", "utf8");
const sent = [];
const intervals = [];
const assistants = [];
const body = { appendChild() {} };

function assistant(text) {
  return { innerText: text, textContent: text };
}

const document = {
  body,
  documentElement: {},
  getElementById() { return null; },
  createElement() {
    return {
      style: {},
      remove() {},
      setAttribute() {},
      textContent: "",
      id: "",
      isConnected: true
    };
  },
  querySelector() { return null; },
  querySelectorAll(selector) {
    if (selector === '[data-message-author-role="assistant"]') return assistants;
    if (selector === "button") return [];
    return [];
  },
  execCommand() { return false; },
};
class FakeMutationObserver {
  constructor(callback) { this.callback = callback; }
  observe() {}
}
const window = { setInterval(callback) { intervals.push(callback); return intervals.length; } };
const chrome = {
  runtime: {
    lastError: null,
    sendMessage(request, callback) {
      sent.push(request);
      if (callback) callback({ ok: true, content: "fixture result" });
    },
  },
};
const context = {
  window, document, chrome,
  location: { href: "https://chatgpt.com/c/test" },
  MutationObserver: FakeMutationObserver,
  console: { info() {}, error() {} },
  setTimeout(callback) { return 1; },
  Date,
  InputEvent: class {},
  HTMLTextAreaElement: class {},
};
const oldOne = assistant('Old marker [[EMPTY1_READ D:\\old\\one.txt]]');
const oldTwo = assistant('Old marker [[EMPTY1_TOOL {"action":"read","path":"D:\\\\old\\\\two.txt"}]]');
assistants.push(oldOne, oldTwo);

vm.runInNewContext(source, context, { filename: "content.js" });
assert.equal(intervals.length, 1, "Assistant scanner should be scheduled");
intervals[0]();
assert.equal(sent.length, 0, "Existing conversation markers must never execute on load");

// No send-button, form, keyboard, or user-message event is simulated.
// A brand-new assistant response element alone must be sufficient.
const streamingReply = assistant("");
assistants.push(streamingReply);
intervals[0]();
streamingReply.innerText = '[[EMPTY1_TOOL {"action":"read","path":"D:\\\\AI\\\\model_playground\\\\bot.py.txt"}]]';
streamingReply.textContent = streamingReply.innerText;
intervals[0]();
assert.equal(sent.length, 1, "A new assistant message must trigger a tool request");
assert.equal(sent[0].type, "EMPTY1_TOOL");
assert.equal(sent[0].command.action, "read");
assert.equal(sent[0].command.path, "D:\\AI\\model_playground\\bot.py.txt");

intervals[0]();
assert.equal(sent.length, 1, "The same marker must not execute twice");

// Newly loaded old history inserted before the original transcript is excluded.
assistants.splice(0, 0, assistant('Historical marker [[EMPTY1_READ D:\\old\\lazy.txt]]'));
intervals[0]();
assert.equal(sent.length, 1, "Older messages inserted above the transcript must be ignored");

// A subsequent fresh assistant response must run without needing a user event.
assistants.push(assistant('[[EMPTY1_READ D:\\AI\\logs\\latest.log :: 20-40]]'));
intervals[0]();
assert.equal(sent.length, 2, "Subsequent assistant messages must also be detected");
assert.equal(sent[1].command.action, "read");
assert.equal(sent[1].command.path, "D:\\AI\\logs\\latest.log");
assert.equal(sent[1].command.startLine, 20);
assert.equal(sent[1].command.endLine, 40);

console.log("EMPTY1 assistant-message tool detection tests passed.");