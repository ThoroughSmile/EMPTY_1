(() => {
  if (window.__empty1LocalReaderLoaded) return;
  window.__empty1LocalReaderLoaded = true;

  const toolPattern = /\[\[EMPTY1_TOOL\s+([\s\S]*?)\s*\]\]/g;
  const readPattern = /\[\[EMPTY1_READ\s+([^\]\r\n]+?)\s*\]\]/g;
  const assistantSelector = '[data-message-author-role="assistant"]';
  const baselineAssistants = new WeakSet();
  const processedByMessage = new WeakMap();
  let statusElement = null;

  function setStatus(message, isError = false) {
    if (!statusElement || !statusElement.isConnected) {
      statusElement = document.createElement("div");
      statusElement.id = "empty1-live-status";
      statusElement.setAttribute("role", "status");
      statusElement.setAttribute("aria-live", "polite");
      Object.assign(statusElement.style, {
        position: "fixed", right: "14px", bottom: "14px", zIndex: "2147483647",
        maxWidth: "360px", padding: "10px 14px", borderRadius: "8px",
        background: "#202124", color: "#fff", font: "12px/1.45 sans-serif",
        boxShadow: "0 3px 18px rgba(0,0,0,.35)", opacity: ".96",
        pointerEvents: "none", whiteSpace: "pre-wrap"
      });
      document.body?.appendChild(statusElement);
    }
    statusElement.textContent = "EMPTY1 · " + message;
    statusElement.style.borderLeft = isError ? "4px solid #e05252" : "4px solid #38a169";
  }

  function parseCommands(text) {
    const commands = [];
    for (const match of text.matchAll(toolPattern)) {
      try {
        const command = JSON.parse(match[1].trim());
        if (command && typeof command === "object" && typeof command.action === "string")
          commands.push({ key: "tool:" + match[1].trim(), command });
      } catch (error) {
        console.error("[EMPTY1] Invalid development-tool request JSON:", error);
        setStatus("Malformed tool request; nothing was run.", true);
      }
    }
    for (const match of text.matchAll(readPattern)) {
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

  function scanAssistantMessages() {
    const assistants = Array.from(document.querySelectorAll(assistantSelector));
    let lastBaselineIndex = -1;
    for (let i = 0; i < assistants.length; i++) {
      if (baselineAssistants.has(assistants[i])) lastBaselineIndex = i;
    }

    // The existing assistant transcript is a fixed baseline. Only assistant
    // message elements created after the last baseline element can be live replies.
    // This avoids dependencies on ChatGPT's send events, composer text, or user DOM.
    for (let i = lastBaselineIndex + 1; i < assistants.length; i++) {
      const node = assistants[i];
      if (baselineAssistants.has(node)) continue;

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
    const pathActions = ["read", "list", "search", "write", "create", "replace", "edit", "patch", "copy", "move", "delete", "mkdir"];
    if (pathActions.includes(action) && !command.path) {
      setStatus("Request missing path; nothing was run.", true);
      return;
    }

    setStatus("Detected " + action + " request. Contacting Windows service…");
    try {
      chrome.runtime.sendMessage({ type: "EMPTY1_TOOL", command }, response => {
        const lastError = chrome.runtime.lastError;
        if (lastError) {
          console.error("[EMPTY1] Extension messaging failed:", lastError.message);
          setStatus("Extension background error: " + lastError.message, true);
          return;
        }
        if (!response) {
          setStatus("No response from extension background service.", true);
          return;
        }
        if (response.ok === false && response.error) {
          setStatus("Windows service error: " + response.error, true);
        } else {
          setStatus("Windows service completed " + action + ". Returning result to chat…");
        }

        const payload = [
          "[EMPTY1 TOOL RESULT]",
          "Operation: " + action,
          "The following is the actual result returned by the local Windows program.",
          JSON.stringify(response, null, 2)
        ].join("\n");
        submitResult(payload);
      });
    } catch (error) {
      console.error("[EMPTY1] Could not send the tool request:", error);
      setStatus("Could not contact extension background service: " + error.message, true);
    }
  }

  function findSendButton() {
    return Array.from(document.querySelectorAll("button")).find(button => {
      const description = [
        button.getAttribute?.("aria-label"),
        button.getAttribute?.("title"),
        button.getAttribute?.("data-testid")
      ].filter(Boolean).join(" ").toLowerCase();
      return description.includes("send");
    }) || null;
  }

  function submitResult(text) {
    const deadline = Date.now() + 12000;
    function attempt() {
      const composer = document.querySelector('[contenteditable="true"][data-testid="prompt-textarea"]') ||
        document.querySelector('[contenteditable="true"][role="textbox"]') ||
        document.querySelector('[contenteditable="true"]') ||
        document.querySelector("textarea");
      if (!composer) {
        if (Date.now() < deadline) return setTimeout(attempt, 350);
        setStatus("Read completed, but ChatGPT's message box was not found.", true);
        return;
      }

      const current = composer instanceof HTMLTextAreaElement
        ? composer.value.trim()
        : (composer.innerText || composer.textContent || "").trim();
      if (current) {
        if (Date.now() < deadline) return setTimeout(attempt, 500);
        setStatus("Read completed, but the message box contains a draft. Result not sent.", true);
        return;
      }

      composer.focus();
      if (composer instanceof HTMLTextAreaElement) {
        const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")?.set;
        if (setter) setter.call(composer, text);
        else composer.value = text;
      } else {
        const inserted = document.execCommand("insertText", false, text);
        const visible = composer.innerText || composer.textContent || "";
        if (!inserted && !visible) composer.textContent = text;
      }
      composer.dispatchEvent(new InputEvent("input", {
        bubbles: true, inputType: "insertText", data: text
      }));

      setTimeout(() => {
        const sendButton = findSendButton();
        if (!sendButton || sendButton.disabled) {
          setStatus("Result is in the message box; send it to continue.", true);
          return;
        }
        sendButton.click();
        setStatus("Result sent back to ChatGPT.");
      }, 500);
    }
    attempt();
  }

  // Capture current transcript identities. Historical markers in these elements
  // are never interpreted as live commands on initial load or page refresh.
  for (const node of document.querySelectorAll(assistantSelector)) baselineAssistants.add(node);

  const observer = new MutationObserver(scanAssistantMessages);
  observer.observe(document.documentElement, { childList: true, subtree: true, characterData: true });
  window.setInterval(scanAssistantMessages, 200);

  console.info("[EMPTY1] Development bridge loaded on ChatGPT:", location.href);
  setStatus("Connected · watching new assistant replies.");
})();