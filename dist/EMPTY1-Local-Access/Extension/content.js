(() => {
  if (window.__empty1LocalReaderLoaded) return;
  window.__empty1LocalReaderLoaded = true;

  const toolPattern = /\[\[EMPTY1_TOOL\s+([\s\S]*?)\s*\]\]/g;
  const readPattern = /\[\[EMPTY1_READ\s+([^\]\r\n]+?)\s*\]\]/g;
  const messageSelector = '[data-message-author-role]';
  const processedByMessage = new WeakMap();
  const knownUsers = new WeakSet();
  const baselineAssistants = new WeakSet();
  let latestNewUserMessage = null;

  function roleOf(node) {
    return node?.getAttribute?.("data-message-author-role") ||
      node?.dataset?.messageAuthorRole || "";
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

  function scanMessages() {
    const messages = Array.from(document.querySelectorAll(messageSelector));
    const users = messages.filter(node => roleOf(node) === "user");
    const lastUser = users[users.length - 1] || null;

    // A message node is the identity of a submission. Do not depend on send-button
    // labels, form events, composer text, or the text being populated synchronously.
    // The last user node is used so history lazily inserted above the conversation
    // cannot activate old assistant messages.
    if (lastUser && !knownUsers.has(lastUser)) {
      // Newly inserted older history nodes are not the active submission.
      for (const node of users) {
        if (node !== lastUser && !knownUsers.has(node)) knownUsers.add(node);
      }
      knownUsers.add(lastUser);
      latestNewUserMessage = lastUser;
      toast("EMPTY1 detected the new user message; watching the assistant response.");
    }

    if (!latestNewUserMessage) return;
    const userIndex = messages.indexOf(latestNewUserMessage);
    if (userIndex < 0) return;

    for (let i = userIndex + 1; i < messages.length; i++) {
      const node = messages[i];
      if (roleOf(node) !== "assistant" || baselineAssistants.has(node)) continue;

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
      toast("EMPTY1 request is missing its path. No operation was run.");
      return;
    }

    toast("EMPTY1 detected a " + action + " request; contacting the Windows service…");
    try {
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
        if (response.ok === false && response.error)
          toast("EMPTY1 Windows service error: " + response.error);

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
      toast("EMPTY1 could not contact its extension background service: " + error.message);
    }
  }

  function findSendButton() {
    const candidates = Array.from(document.querySelectorAll("button"));
    return candidates.find(button => {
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
        toast("The operation completed, but ChatGPT's message box was not found.");
        return;
      }

      const current = composer instanceof HTMLTextAreaElement
        ? composer.value.trim()
        : (composer.innerText || composer.textContent || "").trim();
      if (current) {
        if (Date.now() < deadline) return setTimeout(attempt, 500);
        toast("The operation completed. The message box contains a draft; result was not sent.");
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
          toast("The tool result is ready in the message box. Press Send to return it to ChatGPT.");
          return;
        }
        sendButton.click();
        toast("EMPTY1 tool result returned to ChatGPT.");
      }, 500);
    }
    attempt();
  }

  // Baseline only the messages that exist when the extension loads. New assistant
  // message nodes after a newly inserted user message are eligible; old history is not.
  for (const node of document.querySelectorAll(messageSelector)) {
    const role = roleOf(node);
    if (role === "user") knownUsers.add(node);
    if (role === "assistant") baselineAssistants.add(node);
  }

  const observer = new MutationObserver(scanMessages);
  observer.observe(document.documentElement, { childList: true, subtree: true, characterData: true });
  window.setInterval(scanMessages, 250);

  console.info("[EMPTY1] Development bridge loaded on ChatGPT:", location.href);
  toast("EMPTY1 is connected to this ChatGPT tab.");
})();