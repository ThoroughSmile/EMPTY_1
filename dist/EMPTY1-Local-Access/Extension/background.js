const HOST_NAME = "com.empty1.localreader";

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (message?.type !== "EMPTY1_TOOL") return false;
  if (!sender.tab || !/^https:\/\/(chatgpt\.com|chat\.openai\.com)\//.test(sender.url || "")) {
    sendResponse({ ok: false, error: "Requests are accepted only from ChatGPT." });
    return false;
  }

  const command = message.command;
  if (!command || typeof command !== "object" || typeof command.action !== "string") {
    sendResponse({ ok: false, error: "Invalid EMPTY1 tool request." });
    return false;
  }

  chrome.runtime.sendNativeMessage(HOST_NAME, command, response => {
    const lastError = chrome.runtime.lastError;
    if (lastError) {
      sendResponse({
        ok: false,
        error: "Firefox could not communicate with the EMPTY1 Windows service: " +
          lastError.message + ". Check the installed Runtime folder and native-host registration."
      });
      return;
    }
    sendResponse(response || { ok: false, error: "The EMPTY1 Windows service returned no response." });
  });
  return true;
});