const HOST_NAME = "com.empty1.localreader";
const ALLOWED_HOSTS = new Set(["chatgpt.com", "chat.openai.com"]);

function isTrustedChatSender(sender) {
  if (!sender?.tab || !sender.url) return false;
  try {
    const url = new URL(sender.url);
    return url.protocol === "https:" && ALLOWED_HOSTS.has(url.hostname);
  } catch {
    return false;
  }
}

function sendToNative(command, sendResponse) {
  try {
    chrome.runtime.sendNativeMessage(HOST_NAME, command, response => {
      const lastError = chrome.runtime.lastError;
      if (lastError) {
        sendResponse({
          ok: false,
          error: "Browser could not communicate with the EMPTY1 Windows host: " +
            lastError.message + ". Re-run Install / Update and reload the add-on."
        });
        return;
      }
      sendResponse(response || { ok: false, error: "EMPTY1 Windows host returned no response." });
    });
  } catch (error) {
    sendResponse({ ok: false, error: "Could not start EMPTY1 Windows host: " + error.message });
  }
}

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (message?.type !== "EMPTY1_TOOL" && message?.type !== "EMPTY1_HEALTHCHECK") return false;

  if (!isTrustedChatSender(sender)) {
    sendResponse({ ok: false, error: "EMPTY1 accepts requests only from ChatGPT tabs." });
    return false;
  }

  if (message.type === "EMPTY1_HEALTHCHECK") {
    sendToNative({ action: "ping" }, sendResponse);
    return true;
  }

  const command = message.command;
  if (!command || typeof command !== "object" || Array.isArray(command) ||
      typeof command.action !== "string" || !command.action.trim()) {
    sendResponse({ ok: false, error: "Invalid EMPTY1 tool request." });
    return false;
  }

  sendToNative(command, sendResponse);
  return true;
});