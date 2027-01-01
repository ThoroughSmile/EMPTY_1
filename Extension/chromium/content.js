(() => {
  if (window.__empty1LocalReaderLoaded) return;
  window.__empty1LocalReaderLoaded = true;

  const messageSelector = "[data-message-author-role]";
  const toolPattern = /\[\[EMPTY1_TOOL\s+([\s\S]*?)\s*\]\]/g;
  const readPattern = /\[\[EMPTY1_READ\s+([^\]\r\n]+?)\s*\]\]/g;
  const knownUsers = new WeakSet();
  const baselineAssistants = new WeakSet();
  const processedByMessage = new WeakMap();
  let activeUser = null;
  let statusElement = null;
  let hostReady = false;

  function roleOf(node) {
    return node?.getAttribute?.("data-message-author-role") ||
      node?.dataset?.messageAuthorRole || "";
  }

  function setStatus(message, isError = false) {
    if (!statusElement || !statusElement.isConnected) {
      statusElement = document.createElement("div");
      statusElement.id = "empty1-live-status";
      statusElement.setAttribute("role", "status");
      statusElement.setAttribute("aria-live", "polite");
      Object.assign(statusElement.style, {
        position: "fixed", right: "14px", bottom: "14px", zIndex: "2147483647",
        maxWidth: "390px", padding: "10px 14px", borderRadius: "8px",
        background: "#202124", color: "#fff", font: "12px/1.45 sans-serif",
        boxShadow: "0 3px 18px rgba(0,0,0,.35)", opacity: ".97",
        pointerEvents: "none", whiteSpace: "pre-wrap", borderLeft: "4px solid #d69e2e"
      });
      document.body?.appendChild(statusElement);
    }
    statusElement.textContent = "EMPTY1 · " + message;
    statusElement.style.borderLeftColor = isError ? "#e05252" : (hostReady ? "#38a169" : "#d69e2e");
  }

  function checkHost() {
    setStatus("Extension loaded. Checking Firefox-to-Windows connection…");
    let completed = false;
    const timeout = setTimeout(() => {
      if (!completed) setStatus("No native-host response. Check the Windows installation and Firefox native-messaging registration.", true);
    }, 10000);

    try {
      chrome.runtime.sendMessage({ type: "EMPTY1_HEALTHCHECK" }, response => {
        completed = true;
        clearTimeout(timeout);
        const lastError = chrome.runtime.lastError;
        if (lastError) {
          hostReady = false;
          setStatus("Extension loaded, but browser messaging failed: " + lastError.message, true);
          return;
        }
        if (!response || response.ok !== true) {
          hostReady = false;
          setStatus("Extension loaded, but Windows native host failed: " + (response?.error || "No response"), true);
          return;
        }
        hostReady = true;
        setStatus("Connected to Windows native host. Ready for local requests.");
      });
    } catch (error) {
      completed = true;
      clearTimeout(timeout);
      hostReady = false;
      setStatus("Could not start native-host check: " + error.message, true);
    }
  }

  function parseCommands(text) {
    const commands = [];
    for (const match of text.matchAll(new RegExp(toolPattern.source, "g"))) {
      try {
        const command = JSON.parse(match[1].trim());
        if (command && typeof command === "object" && typeof command.action === "string")
          commands.push({ key: "tool:" + match[1].trim(), command });
      } catch (error) {
        console.error("[EMPTY1] Invalid development-tool request JSON:", error);
        setStatus("Found a malformed EMPTY1 tool request. Nothing was run.", true);
      }
    }
    for (const match of text.matchAll(new RegExp(readPattern.source, "g"))) {
      let path = match[1].trim();
      let startLine = null;
      let endLine = null;
      const range = path.match(/^(.*?)\s+::\s+(\d+)-(\d+)$/);
      if (range) {
        path = range[1].trim();
        startLine = Number(range[2]);
        endLine = Number(range[3]);
      }
      if (path.startsWith('"') && path.endsWith('"')) path = path.slice(1, -1);
      commands.push({
        key: "read:" + path + ":" + startLine + ":" + endLine,
        command: { action: "read", path, startLine, endLine }
      });
    }
    return commands;
  }

  function scanMessages() {
    const messages = Array.from(document.querySelectorAll(messageSelector));
    const users = messages.filter(node => roleOf(node) === "user");
    const unseenUsers = users.filter(node => !knownUsers.has(node));

    if (unseenUsers.length) {
      const newestUnseen = unseenUsers[unseenUsers.length - 1];
      const knownUsersInDom = users.filter(node => knownUsers.has(node));
      const newestKnown = knownUsersInDom[knownUsersInDom.length - 1];
      const isNewTurn = !newestKnown || users.indexOf(newestUnseen) > users.indexOf(newestKnown);

      if (isNewTurn) {
        for (const node of unseenUsers) {
          if (node !== newestUnseen) knownUsers.add(node);
        }
        knownUsers.add(newestUnseen);
        activeUser = newestUnseen;
        setStatus("New user message detected. Watching its assistant response…");
      } else {
        // Older history can be inserted into the transcript later. Treat it as baseline.
        for (const node of unseenUsers) knownUsers.add(node);
      }
    }

    let lastBaselineMessageIndex = -1;
    for (let i = 0; i < messages.length; i++) {
      if (roleOf(messages[i]) === "assistant" && baselineAssistants.has(messages[i]))
        lastBaselineMessageIndex = i;
    }
    const activeUserIndex = activeUser ? messages.indexOf(activeUser) : -1;

    for (let i = 0; i < messages.length; i++) {
      const node = messages[i];
      if (roleOf(node) !== "assistant") continue;

      const isBaseline = baselineAssistants.has(node);
      const followsCurrentUser = activeUserIndex >= 0 && i > activeUserIndex;
      const newAssistantAtTranscriptTail = !isBaseline && i > lastBaselineMessageIndex;
      const eligible = followsCurrentUser || newAssistantAtTranscriptTail;

      if (!eligible) {
        if (!isBaseline) baselineAssistants.add(node);
        continue;
      }

      let processed = processedByMessage.get(node);
      if (!processed) {
        processed = new Set();
        processedByMessage.set(node, processed);
      }

      const text = node.innerText || node.textContent || "";
      for (const item of parseCommands(text)) {
        if (processed.has(item.key)) continue;
        processed.add(item.key);
        execute(item.command);
      }
    }
  }

  function execute(command) {
    const action = String(command.action || "").toLowerCase();
    const pathActions = ["read", "list", "search", "write", "create", "update", "replace", "edit", "patch", "copy", "move", "delete", "mkdir"];
    if (pathActions.includes(action) && !command.path) {
      setStatus("Request is missing its path. Nothing was run.", true);
      return;
    }

    setStatus("Detected " + action + " request. Contacting Windows…");
    try {
      chrome.runtime.sendMessage({ type: "EMPTY1_TOOL", command }, response => {
        const lastError = chrome.runtime.lastError;
        if (lastError) {
          const message = "Extension/native messaging error: " + lastError.message;
          setStatus(message, true);
          submitResult(["[EMPTY1 TOOL RESULT]", "Operation: " + action, message].join("\n"));
          return;
        }
        if (!response) {
          const message = "The Windows native host returned no response.";
          setStatus(message, true);
          submitResult(["[EMPTY1 TOOL RESULT]", "Operation: " + action, message].join("\n"));
          return;
        }

        if (response.ok === false && response.error)
          setStatus("Windows operation failed: " + response.error, true);
        else
          setStatus("Windows completed " + action + ". Returning the actual result to ChatGPT…");

        const payload = [
          "[EMPTY1 TOOL RESULT]",
          "Operation: " + action,
          "This is the actual result returned by the local Windows program.",
          JSON.stringify(response, null, 2)
        ].join("\n");
        submitResult(payload);
      });
    } catch (error) {
      const message = "Could not contact the extension background service: " + error.message;
      setStatus(message, true);
      submitResult(["[EMPTY1 TOOL RESULT]", "Operation: " + action, message].join("\n"));
    }
  }

  function findComposer() {
    return document.querySelector('[contenteditable="true"][data-testid="prompt-textarea"]') ||
      document.querySelector('[contenteditable="true"][role="textbox"]') ||
      document.querySelector('[contenteditable="true"]') ||
      document.querySelector("textarea");
  }

  function composerText(composer) {
    return composer instanceof HTMLTextAreaElement
      ? composer.value
      : (composer.innerText || composer.textContent || "");
  }

  function findSendButton() {
    return document.querySelector('[data-testid="send-button"]') ||
      document.querySelector('button[aria-label*="Send" i]') ||
      document.querySelector('button[title*="Send" i]') ||
      Array.from(document.querySelectorAll("button")).find(button => {
        const description = [
          button.getAttribute?.("aria-label"),
          button.getAttribute?.("title"),
          button.getAttribute?.("data-testid")
        ].filter(Boolean).join(" ").toLowerCase();
        return description.includes("send");
      }) || null;
  }

  function insertIntoComposer(composer, text) {
    composer.focus();
    if (composer instanceof HTMLTextAreaElement) {
      const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")?.set;
      if (setter) setter.call(composer, text);
      else composer.value = text;
      composer.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "insertText", data: text }));
    } else {
      const inserted = document.execCommand("insertText", false, text);
      if (!inserted || !composerText(composer).includes("[EMPTY1 TOOL RESULT]"))
        composer.textContent = text;
      composer.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "insertText", data: text }));
    }
    return composerText(composer).includes("[EMPTY1 TOOL RESULT]");
  }

  function submitResult(text) {
    const deadline = Date.now() + 15000;
    function attempt() {
      const composer = findComposer();
      if (!composer) {
        if (Date.now() < deadline) return setTimeout(attempt, 350);
        setStatus("Operation returned, but ChatGPT's message box was not found. Result was not sent.", true);
        return;
      }

      if (composerText(composer).trim()) {
        if (Date.now() < deadline) return setTimeout(attempt, 500);
        setStatus("Operation returned, but the message box contains your draft. Result was not sent or allowed to overwrite it.", true);
        return;
      }

      if (!insertIntoComposer(composer, text)) {
        setStatus("Operation returned, but ChatGPT rejected the result text. Result was not sent.", true);
        return;
      }

      setTimeout(() => {
        const sendButton = findSendButton();
        if (!sendButton || sendButton.disabled) {
          setStatus("Result is in the message box, but ChatGPT's Send button is unavailable. Nothing was sent.", true);
          return;
        }

        const previousUserCount = document.querySelectorAll('[data-message-author-role="user"]').length;
        sendButton.click();
        setTimeout(() => {
          const users = Array.from(document.querySelectorAll('[data-message-author-role="user"]'));
          const newest = users[users.length - 1];
          const visible = newest ? (newest.innerText || newest.textContent || "") : "";
          if (users.length > previousUserCount && visible.includes("[EMPTY1 TOOL RESULT]"))
            setStatus("Tool result was returned to ChatGPT and confirmed in the conversation.");
          else
            setStatus("Send was clicked, but the returned result is not yet visible as a chat message.", true);
        }, 900);
      }, 400);
    }
    attempt();
  }

  // Ignore all transcript messages already present when this script starts.
  for (const node of document.querySelectorAll(messageSelector)) {
    const role = roleOf(node);
    if (role === "user") knownUsers.add(node);
    if (role === "assistant") baselineAssistants.add(node);
  }

  const observer = new MutationObserver(scanMessages);
  observer.observe(document.documentElement, { childList: true, subtree: true, characterData: true });
  window.setInterval(scanMessages, 250);

  console.info("[EMPTY1] Development bridge loaded:", location.href);
  checkHost();
  scanMessages();
})();