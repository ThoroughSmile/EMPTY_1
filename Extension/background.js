"use strict";
const HOST_NAME = "com.empty1.localreader";
const ALLOWED_HOSTS = new Set(["chatgpt.com", "chat.openai.com"]);
const DIAGNOSTICS_KEY = "empty1.diagnostics.v1";
const RESULT_INDEX_KEY = "empty1.results.index.v1";
const RESULT_KEY_PREFIX = "empty1.result.v1.";
const INLINE_RESULT_CHARS = 12000;
const MAX_SINGLE_RESULT_CHARS = 1500000;
const MAX_TOTAL_RESULT_CHARS = 3500000;
const MAX_CACHED_RESULTS = 20;
const MAX_DIAGNOSTICS = 500;
const MAX_DIAGNOSTIC_DETAIL_CHARS = 1800;
const MAX_FETCH_CHARS = 10000;
let storageQueue = Promise.resolve();

function isTrustedChatSender(sender) {
  if (!sender?.tab || !sender.url) return false;
  try {
    const url = new URL(sender.url);
    return url.protocol === "https:" && ALLOWED_HOSTS.has(url.hostname);
  } catch { return false; }
}
function storageGet(keys) {
  return new Promise((resolve, reject) => {
    try {
      chrome.storage.local.get(keys, value => {
        const error = chrome.runtime.lastError;
        if (error) reject(new Error(error.message));
        else resolve(value || {});
      });
    } catch (error) { reject(error); }
  });
}
function storageSet(value) {
  return new Promise((resolve, reject) => {
    try {
      chrome.storage.local.set(value, () => {
        const error = chrome.runtime.lastError;
        if (error) reject(new Error(error.message));
        else resolve();
      });
    } catch (error) { reject(error); }
  });
}
function storageRemove(keys) {
  return new Promise((resolve, reject) => {
    try {
      chrome.storage.local.remove(keys, () => {
        const error = chrome.runtime.lastError;
        if (error) reject(new Error(error.message));
        else resolve();
      });
    } catch (error) { reject(error); }
  });
}
function enqueueStorage(task) {
  const next = storageQueue.then(task, task);
  storageQueue = next.catch(() => {});
  return next;
}
function compactDetails(details) {
  if (!details || typeof details !== "object") return {};
  let text;
  try { text = JSON.stringify(details); }
  catch { return { note: "Diagnostic details could not be serialized." }; }
  return text.length <= MAX_DIAGNOSTIC_DETAIL_CHARS
    ? details : { truncated: true, preview: text.slice(0, MAX_DIAGNOSTIC_DETAIL_CHARS) };
}
function appendDiagnostic(entry) {
  const record = {
    timestamp: typeof entry.timestamp === "string" ? entry.timestamp : new Date().toISOString(),
    event: String(entry.event || "unspecified").slice(0, 80),
    requestId: typeof entry.requestId === "string" ? entry.requestId.slice(0, 100) : null,
    action: typeof entry.action === "string" ? entry.action.slice(0, 60) : null,
    conversationPath: typeof entry.conversationPath === "string" ? entry.conversationPath.slice(0, 200) : null,
    details: compactDetails(entry.details)
  };
  return enqueueStorage(async () => {
    const stored = await storageGet([DIAGNOSTICS_KEY]);
    const events = Array.isArray(stored[DIAGNOSTICS_KEY]) ? stored[DIAGNOSTICS_KEY] : [];
    events.push(record);
    if (events.length > MAX_DIAGNOSTICS) events.splice(0, events.length - MAX_DIAGNOSTICS);
    await storageSet({ [DIAGNOSTICS_KEY]: events });
  });
}
function makeResultId() {
  return "R-" + Date.now().toString(36) + "-" + Math.random().toString(36).slice(2, 10);
}
function responsePreview(response) {
  const preview = {
    ok: response?.ok !== false,
    path: response?.path ?? null,
    sizeBytes: response?.sizeBytes ?? null,
    modifiedUtc: response?.modifiedUtc ?? null,
    truncated: response?.truncated ?? false,
    error: response?.error ?? null,
    processId: response?.processId ?? null,
    exitCode: response?.exitCode ?? null,
    processState: response?.processState ?? null,
    jobId: response?.jobId ?? null,
    startedUtc: response?.startedUtc ?? null,
    finishedUtc: response?.finishedUtc ?? null
  };
  if (typeof response?.content === "string") preview.contentPreview = response.content.slice(0, 1200);
  if (typeof response?.stdout === "string") preview.stdoutPreview = response.stdout.slice(0, 1200);
  if (typeof response?.stderr === "string") preview.stderrPreview = response.stderr.slice(0, 1200);
  if (Array.isArray(response?.items)) {
    preview.itemCount = response.items.length;
    preview.itemsPreview = response.items.slice(0, 5);
  }
  if (Array.isArray(response?.matches)) {
    preview.matchCount = response.matches.length;
    preview.matchesPreview = response.matches.slice(0, 5);
  }
  return preview;
}
async function cacheLargeResponse(action, response) {
  const serialized = JSON.stringify(response);
  if (serialized.length <= INLINE_RESULT_CHARS) return response;
  if (serialized.length > MAX_SINGLE_RESULT_CHARS) {
    return {
      ...responsePreview(response), action, cached: false, resultChars: serialized.length,
      cacheError: "This result exceeds EMPTY1's local cache limit. Use a narrower read/search or smaller output range."
    };
  }
  const resultId = makeResultId();
  const key = RESULT_KEY_PREFIX + resultId;
  try {
    await enqueueStorage(async () => {
      const stored = await storageGet([RESULT_INDEX_KEY]);
      const index = Array.isArray(stored[RESULT_INDEX_KEY]) ? stored[RESULT_INDEX_KEY] : [];
      index.push({ id: resultId, createdUtc: new Date().toISOString(), chars: serialized.length, action });
      let total = index.reduce((sum, item) => sum + (Number(item.chars) || 0), 0);
      const removed = [];
      while (index.length > MAX_CACHED_RESULTS || total > MAX_TOTAL_RESULT_CHARS) {
        const old = index.shift();
        if (!old) break;
        total -= Number(old.chars) || 0;
        removed.push(RESULT_KEY_PREFIX + old.id);
      }
      if (removed.length) await storageRemove(removed);
      await storageSet({
        [key]: { id: resultId, action, createdUtc: new Date().toISOString(), response },
        [RESULT_INDEX_KEY]: index
      });
    });
  } catch (error) {
    return {
      ...responsePreview(response), action, cached: false, resultChars: serialized.length,
      cacheError: "Could not cache the full result: " + String(error.message || error).slice(0, 250)
    };
  }
  return {
    ok: response?.ok !== false, action, resultId, cached: true,
    resultChars: serialized.length,
    summary: "Full result cached locally. Use fetch_result with this resultId to retrieve only the needed field and range.",
    ...responsePreview(response),
    retrievalExample: { action: "fetch_result", resultId, field: "content", offset: 0, length: 8000 }
  };
}
async function fetchStoredResult(command) {
  const resultId = String(command.resultId || "").trim();
  if (!/^R-[a-z0-9]+-[a-z0-9]+$/i.test(resultId))
    return { ok: false, action: "fetch_result", error: "A valid resultId is required." };
  const stored = await storageGet([RESULT_KEY_PREFIX + resultId]);
  const entry = stored[RESULT_KEY_PREFIX + resultId];
  if (!entry?.response)
    return { ok: false, action: "fetch_result", resultId, error: "Result is missing or has been evicted from the local cache." };
  const field = String(command.field || "content").toLowerCase();
  let value;
  if (field === "json") value = JSON.stringify(entry.response, null, 2);
  else if (["content", "stdout", "stderr"].includes(field)) {
    if (typeof entry.response[field] !== "string")
      return { ok: false, action: "fetch_result", resultId, error: "The cached response has no text field named " + field + "." };
    value = entry.response[field];
  } else {
    return { ok: false, action: "fetch_result", resultId, error: "field must be content, stdout, stderr, or json." };
  }
  const offset = Math.max(0, Math.floor(Number(command.offset) || 0));
  const length = Math.min(MAX_FETCH_CHARS, Math.max(1, Math.floor(Number(command.length) || 8000)));
  const content = value.slice(offset, offset + length);
  return {
    ok: true, action: "fetch_result", resultId, originalAction: entry.action,
    field, offset, totalChars: value.length, returnedChars: content.length,
    hasMore: offset + content.length < value.length,
    nextOffset: offset + content.length < value.length ? offset + content.length : null,
    content
  };
}
async function getDiagnostics(command) {
  const stored = await storageGet([DIAGNOSTICS_KEY]);
  const events = Array.isArray(stored[DIAGNOSTICS_KEY]) ? stored[DIAGNOSTICS_KEY] : [];
  const limit = Math.min(50, Math.max(1, Math.floor(Number(command.limit) || 20)));
  const selected = events.slice(-limit);
  return { ok: true, action: "diagnostics", totalStored: events.length, returned: selected.length, events: selected };
}
async function handleLocalTool(command, sendResponse, requestId) {
  try {
    let response = command.action === "fetch_result"
      ? await fetchStoredResult(command) : await getDiagnostics(command);
    if (command.action === "diagnostics")
      response = await cacheLargeResponse("diagnostics", response);
    await appendDiagnostic({
      event: command.action === "fetch_result" ? "result_cache_read" : "diagnostics_read",
      requestId, action: command.action,
      details: { resultId: command.resultId || null, field: command.field || null, offset: command.offset || 0 }
    });
    sendResponse(response);
  } catch (error) {
    sendResponse({ ok: false, action: command.action, error: "Local EMPTY1 storage error: " + String(error.message || error).slice(0, 350) });
  }
}
function sendToNative(command, sendResponse, requestId) {
  const action = String(command?.action || "unknown").toLowerCase();
  const started = Date.now();
  const startLog = appendDiagnostic({
    event: "native_request_started", requestId, action,
    details: { timeoutMs: command.timeoutMs ?? command.TimeoutMs ?? null, path: typeof command.path === "string" ? command.path.slice(0, 500) : null }
  }).catch(() => {});
  try {
    chrome.runtime.sendNativeMessage(HOST_NAME, command, response => {
      const lastError = chrome.runtime.lastError;
      if (lastError) {
        const errorResponse = {
          ok: false,
          error: "Browser could not communicate with the EMPTY1 Windows host: " +
            lastError.message + ". Re-run Install / Update and reload the add-on."
        };
        Promise.resolve(startLog).then(() => appendDiagnostic({
          event: "native_messaging_error", requestId, action,
          details: { durationMs: Date.now() - started, error: lastError.message }
        })).then(() => sendResponse(errorResponse), () => sendResponse(errorResponse));
        return;
      }
      const actual = response || { ok: false, error: "EMPTY1 Windows host returned no response." };
      Promise.resolve(startLog).then(async () => {
        const compact = await cacheLargeResponse(action, actual);
        await appendDiagnostic({
          event: "native_response_received", requestId, action,
          details: {
            durationMs: Date.now() - started, ok: actual.ok !== false,
            resultId: compact.resultId || null, resultChars: JSON.stringify(actual).length,
            cached: compact.cached === true, error: actual.error ? String(actual.error).slice(0, 400) : null
          }
        });
        sendResponse(compact);
      }).catch(error => sendResponse({
        ...responsePreview(actual), action, ok: actual.ok !== false,
        cacheError: "Result processing failed: " + String(error.message || error).slice(0, 250)
      }));
    });
  } catch (error) {
    const result = { ok: false, error: "Could not start EMPTY1 Windows host: " + error.message };
    appendDiagnostic({
      event: "native_start_error", requestId, action,
      details: { durationMs: Date.now() - started, error: error.message }
    }).then(() => sendResponse(result), () => sendResponse(result));
  }
}
chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!["EMPTY1_TOOL", "EMPTY1_HEALTHCHECK", "EMPTY1_DIAGNOSTIC"].includes(message?.type)) return false;
  if (!isTrustedChatSender(sender)) {
    sendResponse({ ok: false, error: "EMPTY1 accepts requests only from ChatGPT tabs." });
    return false;
  }
  if (message.type === "EMPTY1_DIAGNOSTIC") {
    appendDiagnostic(message).then(
      () => sendResponse({ ok: true }),
      error => sendResponse({ ok: false, error: String(error.message || error) })
    );
    return true;
  }
  if (message.type === "EMPTY1_HEALTHCHECK") {
    sendToNative({ action: "ping" }, sendResponse, "health-" + Date.now().toString(36));
    return true;
  }
  const command = message.command;
  if (!command || typeof command !== "object" || Array.isArray(command) ||
      typeof command.action !== "string" || !command.action.trim()) {
    sendResponse({ ok: false, error: "Invalid EMPTY1 tool request." });
    return false;
  }
  const requestId = typeof message.requestId === "string"
    ? message.requestId.slice(0, 100) : "r-" + Date.now().toString(36);
  if (["diagnostics", "fetch_result"].includes(command.action)) {
    handleLocalTool(command, sendResponse, requestId);
    return true;
  }
  sendToNative(command, sendResponse, requestId);
  return true;
});
