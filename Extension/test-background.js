"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(__dirname + "/background.js", "utf8");
let listener;
let nativeRequest;
let nativeCallback;
let responseValue;
const chrome = {
  runtime: {
    lastError: null,
    onMessage: { addListener(callback) { listener = callback; } },
    sendNativeMessage(host, request, callback) {
      assert.equal(host, "com.empty1.localreader");
      nativeRequest = request;
      nativeCallback = callback;
    }
  }
};
vm.runInNewContext(source, { chrome, console });

const request = { action: "read", path: "C:\\test.txt" };
let response;
const keepChannelOpen = listener(
  { type: "EMPTY1_TOOL", command: request },
  { tab: { id: 1 }, url: "https://chatgpt.com/c/test" },
  value => { response = value; }
);
assert.equal(keepChannelOpen, true, "Native response channel must remain open");
assert.deepEqual(nativeRequest, request, "Extension must forward the structured request unchanged");
nativeCallback({ ok: true, content: "local read succeeded" });
assert.equal(response.ok, true);
assert.equal(response.content, "local read succeeded");

response = undefined;
listener(
  { type: "EMPTY1_TOOL", command: request },
  { tab: { id: 2 }, url: "https://example.com/" },
  value => { response = value; }
);
assert.equal(response.ok, false, "Requests from other origins must be rejected");

response = undefined;
listener(
  { type: "EMPTY1_TOOL", command: { path: "C:\\test.txt" } },
  { tab: { id: 3 }, url: "https://chatgpt.com/c/test" },
  value => { response = value; }
);
assert.equal(response.ok, false, "Malformed tool requests must be rejected");

console.log("EMPTY1 background native-messaging tests passed.");