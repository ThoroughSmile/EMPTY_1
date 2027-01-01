"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const source = fs.readFileSync(__dirname + "/background.js", "utf8");
let listener;
const nativeCalls = [];
const storageData = {};
const chrome = {
  runtime: {
    lastError: null,
    onMessage: { addListener(callback) { listener = callback; } },
    sendNativeMessage(host, request, callback) { nativeCalls.push({ host, request, callback }); }
  },
  storage: {
    local: {
      get(keys, callback) {
        const result = {};
        for (const key of (Array.isArray(keys) ? keys : [keys]))
          if (Object.prototype.hasOwnProperty.call(storageData, key)) result[key] = storageData[key];
        callback(result);
      },
      set(values, callback) { Object.assign(storageData, values); callback(); },
      remove(keys, callback) {
        for (const key of (Array.isArray(keys) ? keys : [keys])) delete storageData[key];
        callback();
      }
    }
  }
};
vm.runInNewContext(source, { chrome, URL, Date, Math, JSON, Promise, String, Number, Array, Object });
const sender = url => ({ tab: { id: 1 }, url });
function invoke(message, url = "https://chatgpt.com/c/empty1-test") {
  return new Promise(resolve => listener(message, sender(url), resolve));
}
(async () => {
  let pending = invoke({ type: "EMPTY1_HEALTHCHECK" });
  assert.equal(nativeCalls[0].host, "com.empty1.localreader");
  assert.equal(nativeCalls[0].request.action, "ping");
  nativeCalls[0].callback({ ok: true, content: "ready" });
  assert.equal((await pending).ok, true);

  pending = invoke({
    type: "EMPTY1_TOOL", requestId: "r-small",
    command: { action: "read", path: "C:\\small.txt" }
  });
  nativeCalls[1].callback({ ok: true, content: "small read result" });
  const small = await pending;
  assert.equal(small.content, "small read result");
  assert.equal(small.cached, undefined);

  const largeText = "large-result-line\n".repeat(1400);
  pending = invoke({
    type: "EMPTY1_TOOL", requestId: "r-large",
    command: { action: "read", path: "C:\\large.txt" }
  });
  nativeCalls[2].callback({
    ok: true, path: "C:\\large.txt", content: largeText, sizeBytes: largeText.length
  });
  const large = await pending;
  assert.equal(large.cached, true);
  assert.ok(large.resultId);
  assert.ok(large.contentPreview.length < largeText.length);

  const fetched = await invoke({
    type: "EMPTY1_TOOL", requestId: "r-fetch",
    command: { action: "fetch_result", resultId: large.resultId, field: "content", offset: 0, length: 5000 }
  });
  assert.equal(fetched.ok, true);
  assert.equal(fetched.content, largeText.slice(0, 5000));
  assert.equal(fetched.hasMore, true);
  assert.equal(fetched.nextOffset, 5000);

  const logged = await invoke({
    type: "EMPTY1_DIAGNOSTIC", event: "submission_match_timeout",
    requestId: "r-timeout", action: "read",
    details: { source: "send-button", composerLength: 24 }
  });
  assert.equal(logged.ok, true);

  storageData["empty1.diagnostics.v1"] = [
    ...Array.from({ length: 48 }, (_, i) => ({
      timestamp: new Date().toISOString(), event: "fixture_event_" + i,
      requestId: "fixture-" + i, action: "read", conversationPath: "/fixture",
      details: { message: "diagnostic detail ".repeat(90) }
    })),
    { timestamp: new Date().toISOString(), event: "submission_match_timeout", requestId: "r-timeout", action: "read", details: { source: "send-button" } },
    { timestamp: new Date().toISOString(), event: "native_response_received", requestId: "r-native", action: "read", details: { durationMs: 12 } }
  ];
  const diagnostics = await invoke({
    type: "EMPTY1_TOOL", requestId: "r-diag",
    command: { action: "diagnostics", limit: 50 }
  });
  assert.equal(diagnostics.ok, true);
  assert.equal(diagnostics.cached, true, "Large diagnostic reports should also be cached.");
  assert.ok(diagnostics.resultId);
  const diagnosticsPage = await invoke({
    type: "EMPTY1_TOOL", requestId: "r-diag-page",
    command: { action: "fetch_result", resultId: diagnostics.resultId, field: "json", offset: 0, length: 5000 }
  });
  assert.equal(diagnosticsPage.ok, true);
  assert.equal(diagnosticsPage.returnedChars, 5000);
  assert.equal(diagnosticsPage.hasMore, true);

  const callsBeforeFetchMiss = nativeCalls.length;
  const missing = await invoke({
    type: "EMPTY1_TOOL",
    command: { action: "fetch_result", resultId: "R-not-cached", field: "content" }
  });
  assert.equal(missing.ok, false);
  assert.equal(nativeCalls.length, callsBeforeFetchMiss);

  const untrusted = await invoke(
    { type: "EMPTY1_TOOL", command: { action: "ping" } },
    "https://example.com/"
  );
  assert.equal(untrusted.ok, false);

  chrome.runtime.lastError = { message: "host unavailable" };
  pending = invoke({ type: "EMPTY1_TOOL", requestId: "r-error", command: { action: "ping" } });
  nativeCalls[nativeCalls.length - 1].callback(null);
  const nativeError = await pending;
  chrome.runtime.lastError = null;
  assert.equal(nativeError.ok, false);
  assert.ok(nativeError.error.includes("host unavailable"));

  console.log("EMPTY1 background native messaging, result caching, selective retrieval, and bounded diagnostics tests passed.");
})().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
