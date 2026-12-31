const HOST_NAME = "com.empty1.localreader";

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (message?.type !== "EMPTY1_READ_FILE") return false;
  if (!sender.tab || !/^https:\/\/(chatgpt\.com|chat\.openai\.com)\//.test(sender.url || "")) {
    sendResponse({ ok: false, error: "Requests are accepted only from ChatGPT." });
    return false;
  }
  chrome.runtime.sendNativeMessage(HOST_NAME, {
    action: "read",
    path: String(message.path || ""),
    startLine: Number.isInteger(message.startLine) ? message.startLine : null,
    endLine: Number.isInteger(message.endLine) ? message.endLine : null
  }, response => {
    const lastError = chrome.runtime.lastError;
    if (lastError) {
      sendResponse({ ok: false, error: "The Windows reader could not be started or connected: " + lastError.message + ". Check the registered native-host manifest and installed Runtime folder." });
      return;
    }
    sendResponse(response || { ok: false, error: "The Windows reader returned no response." });
  });
  return true;
});
