(() => {
  if (window.__empty1LocalReaderLoaded) return;
  window.__empty1LocalReaderLoaded = true;

  const toolPattern = /\[\[EMPTY1_TOOL\s+([\s\S]*?)\s*\]\]/g;
  const readPattern = /\[\[EMPTY1_READ\s+([^\]\r\n]+?)\s*\]\]/g;
  const userSelector = '[data-message-author-role="user"]';
  const assistantSelector = '[data-message-author-role="assistant"]';
  const knownUsers = new WeakSet();
  const processedByMessage = new WeakMap();
  let waitingForUserMessage = false;
  let expectedUserText = "";
  let currentTurnHasUser = false;
  let assistantBaseline = new Set();

  function normalize(value) {
    return String(value || "").replace(/\s+/g, " ").trim();
  }

  function composerText() {
    const composer = document.querySelector('[contenteditable="true"][data-testid="prompt-textarea"]') ||
      document.querySelector('[contenteditable="true"][role="textbox"]') ||
      document.querySelector("textarea");
    return normalize(composer instanceof HTMLTextAreaElement ? composer.value : composer?.innerText || composer?.textContent);
  }

  function toast(message) {
    const old = document.getElementById("empty1-reader-toast");
    if (old) old.remove();
    const el = document.createElement("div");
    el.id = "empty1-reader-toast";
    el.textContent = message;
    Object.assign(el.style, {
      position: "fixed", right: "18px", bottom: "18px", zIndex: "2147483647",
      maxWidth: "420px", padding: "12px 16px", borderRadius: "8px",
      background: "#202124", color: "#fff", font: "13px/1.4 sans-serif",
      boxShadow: "0 3px 18px rgba(0,0,0,.35)"
    });
    document.body?.appendChild(el);
    setTimeout(() => el.remove(), 7000);
  }

  function armTurn() {
    // ChatGPT can create an empty assistant response node before its user message
    // becomes visible. Snapshot assistant nodes at submission so that early nodes
    // remain eligible when their message content arrives.
    if (waitingForUserMessage) return;
    expectedUserText = composerText();
    waitingForUserMessage = true;
    currentTurnHasUser = false;
    assistantBaseline = new Set(document.querySelectorAll(assistantSelector));
  }

  // Arm only on a real submission. Repeated click + submit events for the same
  // turn must not replace the assistant baseline or lose an early response node.
  document.addEventListener("submit", event => {
    if (event.target?.querySelector?.('[contenteditable="true"][data-testid="prompt-textarea"], textarea')) armTurn();
  }, true);

  document.addEventListener("click", event => {
    const button = event.target?.closest?.('button[data-testid="send-button"], button[aria-label="Send prompt"]');
    if (button) armTurn();
  }, true);

  function parseCommands(text) {
    const commands = [];
    for (const match of text.matchAll(toolPattern)) {
      try {
        const command = JSON.parse(match[1].trim());
        if (command && typeof command === "object" && typeof command.action === "string")
          commands.push({ key: "tool:" + match[1].trim(), command });
      } catch (error) {
        console.error("[EMPTY1] Invalid development-tool request JSON:", error);
        toast("EMPTY1 found an invalid tool request. No operation was run.");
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

  function scanAssistant() {
    const users = Array.from(document.querySelectorAll(userSelector));
    for (const node of users) {
      if (knownUsers.has(node)) continue;
      knownUsers.add(node);
      if (!waitingForUserMessage) continue;
      const submittedText = normalize(node.innerText || node.textContent);
      if (!expectedUserText || submittedText.includes(expectedUserText)) {
        waitingForUserMessage = false;
        currentTurnHasUser = true;
      }
    }

    if (!currentTurnHasUser) return;

    // Process every assistant node created after this user submission, not just
    // the first one. ChatGPT may insert a placeholder early or split a response
    // into multiple assistant messages before the final visible response.
    const assistants = Array.from(document.querySelectorAll(assistantSelector));
    for (const node of assistants) {
      if (assistantBaseline.has(node)) continue;
      const text = node.innerText || node.textContent || "";
      let processed = processedByMessage.get(node);
      if (!processed) {
        processed = new Set();
        processedByMessage.set(node, processed);
      }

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
      toast("EMPTY1 request is missing its path. No operation was run.");
      return;
    }

    toast("EMPTY1 is executing: " + action + "…");
    chrome.runtime.sendMessage({ type: "EMPTY1_TOOL", command }, response => {
      const lastError = chrome.runtime.lastError;
      if (lastError) {
        console.error("[EMPTY1] Extension messaging failed:", lastError.message);
        toast("EMPTY1 extension error: " + lastError.message);
        return;
      }
      if (!response) {
        toast("EMPTY1 received no response from the Windows development service.");
        return;
      }
      const payload = [
        "[EMPTY1 TOOL RESULT]",
        "Operation: " + action,
        "The following is the actual result returned by the local Windows program.",
        JSON.stringify(response, null, 2)
      ].join("\n");
      submitResult(payload);
    });
  }

  function submitResult(text) {
    const deadline = Date.now() + 12000;
    function attempt() {
      const composer = document.querySelector('[contenteditable="true"][data-testid="prompt-textarea"]') ||
        document.querySelector('[contenteditable="true"][role="textbox"]') ||
        document.querySelector("textarea");
      if (!composer) {
        if (Date.now() < deadline) return setTimeout(attempt, 350);
        toast("The operation completed, but ChatGPT's message box was not found.");
        return;
      }
      const current = composer instanceof HTMLTextAreaElement ? composer.value.trim() : (composer.innerText || "").trim();
      if (current) {
        if (Date.now() < deadline) return setTimeout(attempt, 500);
        toast("The operation completed. The message box contains a draft; result was not sent.");
        return;
      }
      composer.focus();
      if (composer instanceof HTMLTextAreaElement) {
        const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")?.set;
        if (setter) setter.call(composer, text); else composer.value = text;
        composer.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "insertText", data: text }));
      } else {
        document.execCommand("insertText", false, text);
      }
      setTimeout(() => {
        const sendButton = document.querySelector('button[data-testid="send-button"]') ||
          Array.from(document.querySelectorAll("button")).find(button => /send/i.test(button.getAttribute("aria-label") || ""));
        if (!sendButton || sendButton.disabled) {
          toast("The tool result is ready in the message box. Press Send to return it to ChatGPT.");
          return;
        }
        sendButton.click();
        toast("EMPTY1 tool result returned to ChatGPT.");
      }, 500);
    }
    attempt();
  }

  // Existing conversation messages are baseline history, never executable commands.
  for (const node of document.querySelectorAll(userSelector)) knownUsers.add(node);

  const observer = new MutationObserver(scanAssistant);
  observer.observe(document.documentElement, { childList: true, subtree: true, characterData: true });
  window.setInterval(scanAssistant, 400);

  console.info("[EMPTY1] Development bridge loaded on ChatGPT:", location.href);
  toast("EMPTY1 is connected to this ChatGPT tab.");
})();