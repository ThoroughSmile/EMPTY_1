(() => {
  if (window.__empty1LocalReaderLoaded) return;
  window.__empty1LocalReaderLoaded = true;

  const legacyMessageSelector = "[data-message-author-role]";
  const modernUserBubbleSelector = '[data-user-message-bubble="true"]';
  const modernUserUnitSelector =
    '[data-chatgpt-search-unit-key$=":user"], [data-content-search-unit-key$=":user"]';
  const modernAssistantUnitSelector =
    '[data-chatgpt-search-unit-key$=":assistant"], [data-content-search-unit-key$=":assistant"]';
  const modernAssistantBodySelector = '[data-markdown-text-style="assistant-message"]';
  const readPattern = /\[\[EMPTY1_READ\s+([^\r\n]+?)\s*\]\]/g;
  const SUBMISSION_MATCH_TIMEOUT_MS = 60000;
  const SEND_FALLBACK_WINDOW_MS = 60000;
  const RESULT_READY_TIMEOUT_MS = 90000;
  const RESULT_CONFIRM_TIMEOUT_MS = 60000;
  const MESSAGE_SCAN_FALLBACK_MS = 500;
  const knownUsers = new WeakSet();
  const baselineAssistants = new WeakSet();
  const processedByMessage = new WeakMap();
  const activeTurnCommandKeys = new Set();
  const pendingSubmissions = [];
  const commandQueue = [];
  let commandInFlight = false;
  let overflowQueuedForTurn = false;
  let activeUser = null;
  let activeUserText = "";
  let activeAssistantNodesAtSend = new Set();
  let activeConversation = new URL(location.href).pathname;
  let statusElement = null;
  let statusTimer = null;
  let hostReady = false;
  // Nonzero only while EMPTY1 synchronously clicks Send to return its own tool result.
  let internalResultSendDepth = 0;

  function roleOf(node) {
    if (!node) return "";
    const legacyRole = node.getAttribute?.("data-message-author-role") ||
      node.dataset?.messageAuthorRole;
    if (legacyRole === "user" || legacyRole === "assistant") return legacyRole;

    const explicitRole = node.getAttribute?.("data-conversation-role") ||
      node.dataset?.conversationRole;
    if (explicitRole === "user" || explicitRole === "assistant") return explicitRole;

    const userBubble = node.getAttribute?.("data-user-message-bubble") ||
      node.dataset?.userMessageBubble;
    if (userBubble === "true") return "user";

    const unitKey = node.getAttribute?.("data-chatgpt-search-unit-key") ||
      node.getAttribute?.("data-content-search-unit-key") ||
      node.dataset?.chatgptSearchUnitKey ||
      node.dataset?.contentSearchUnitKey || "";
    const unitRole = String(unitKey).match(/:(user|assistant)$/i)?.[1]?.toLowerCase();
    if (unitRole) return unitRole;

    const markdownStyle = node.getAttribute?.("data-markdown-text-style") ||
      node.dataset?.markdownTextStyle;
    return markdownStyle === "assistant-message" ? "assistant" : "";
  }

  function getMessageNodes() {
    const nodes = new Set();
    const add = node => {
      const role = roleOf(node);
      if (role === "user" || role === "assistant") nodes.add(node);
    };
    const query = selector => Array.from(document.querySelectorAll(selector) || []);

    for (const node of query(legacyMessageSelector)) add(node);

    const userBubbles = query(modernUserBubbleSelector);
    const userBubbleSet = new Set(userBubbles);
    for (const node of userBubbles) add(node);

    // Prefer the rendered user bubble over its enclosing search-unit wrapper.
    // Keep the unit as a fallback for variants that expose no user bubble.
    for (const node of query(modernUserUnitSelector)) {
      if (roleOf(node) !== "user") continue;
      if (userBubbleSet.has(node) || node.matches?.(modernUserBubbleSelector) ||
          node.querySelector?.(modernUserBubbleSelector))
        continue;
      add(node);
    }

    const assistantUnits = query(modernAssistantUnitSelector);
    const assistantUnitSet = new Set(assistantUnits);
    for (const node of assistantUnits) add(node);

    // Some layouts expose an assistant markdown body without its search unit.
    for (const node of query(modernAssistantBodySelector)) {
      let ancestor = node.parentElement;
      let coveredByUnit = assistantUnitSet.has(node);
      while (!coveredByUnit && ancestor) {
        if (assistantUnitSet.has(ancestor) ||
            ancestor.matches?.(modernAssistantUnitSelector)) {
          coveredByUnit = true;
          break;
        }
        ancestor = ancestor.parentElement;
      }
      if (!coveredByUnit) add(node);
    }

    return Array.from(nodes).sort((left, right) => {
      const relation = left.compareDocumentPosition?.(right);
      if (typeof relation !== "number") return 0;
      if (relation & 4) return -1;
      if (relation & 2) return 1;
      return 0;
    });
  }

  function normalizeText(value) {
    return String(value || "")
      .replace(/[\u200B-\u200D\uFEFF]/g, "")
      .replace(/\s+/g, " ")
      .trim();
  }

  function createRequestId(prefix = "r") {
    return prefix + "-" + Date.now().toString(36) + "-" +
      Math.random().toString(36).slice(2, 10);
  }

  function recordDiagnostic(event, details = {}) {
    try {
      const pending = chrome.runtime.sendMessage({
        type: "EMPTY1_DIAGNOSTIC",
        event,
        requestId: details.requestId || null,
        action: details.action || null,
        details,
        timestamp: new Date().toISOString(),
        conversationPath: new URL(location.href).pathname
      }, () => {});
      if (pending && typeof pending.catch === "function") pending.catch(() => {});
    } catch { }
  }

  function setStatus(message, isError = false) {
    if (!statusElement || !statusElement.isConnected) {
      statusElement = document.createElement("div");
      statusElement.id = "empty1-live-status";
      statusElement.setAttribute("role", "status");
      statusElement.setAttribute("aria-live", "polite");
      Object.assign(statusElement.style, {
        position: "fixed", top: "12px", right: "12px", zIndex: "2147483647",
        maxWidth: "320px", padding: "8px 12px", borderRadius: "8px",
        background: "#202124", color: "#fff", font: "12px/1.45 sans-serif",
        boxShadow: "0 3px 18px rgba(0,0,0,.28)", opacity: ".97",
        pointerEvents: "none", whiteSpace: "pre-wrap", borderLeft: "4px solid #d69e2e"
      });
      document.body?.appendChild(statusElement);
    }
    const currentElement = statusElement;
    statusElement.textContent = "EMPTY1 · " + message;
    statusElement.style.borderLeftColor = isError ? "#e05252" : (hostReady ? "#38a169" : "#d69e2e");

    // Status is a transient toast, not a permanent overlay. A new status replaces
    // the previous timer; errors remain visible slightly longer for diagnosis.
    if (statusTimer !== null) clearTimeout(statusTimer);
    statusTimer = setTimeout(() => {
      if (statusElement !== currentElement) return;
      currentElement.remove();
      statusElement = null;
      statusTimer = null;
    }, isError ? 8000 : 4200);
  }

  function findComposer() {
    return document.querySelector("#prompt-textarea") ||
      document.querySelector('[data-testid="prompt-textarea"]') ||
      document.querySelector('[data-testid="composer-text-input"]') ||
      document.querySelector('[contenteditable="true"][data-testid="prompt-textarea"]') ||
      document.querySelector('[contenteditable="true"][role="textbox"]') ||
      document.querySelector('[contenteditable="true"]') ||
      document.querySelector("textarea");
  }

  function composerText(composer) {
    if (!composer) return "";
    return composer instanceof HTMLTextAreaElement
      ? composer.value
      : (composer.innerText || composer.textContent || "");
  }

  function isSendButton(button) {
    if (!button) return false;
    const testId = button.getAttribute?.("data-testid") || "";
    const id = button.getAttribute?.("id") || "";
    if (/^(?:send-button|composer-submit-button)$/i.test(testId) ||
        id === "composer-submit-button")
      return true;

    return [
      button.getAttribute?.("aria-label"),
      button.getAttribute?.("title")
    ].some(value => typeof value === "string" &&
      /^(?:send|send message|send prompt)$/i.test(value.trim()));
  }

  function isUnavailableControl(button) {
    return !!(button?.disabled ||
      button?.getAttribute?.("aria-disabled") === "true");
  }

  function findSendButton() {
    const selectors = [
      "#composer-submit-button",
      '[data-testid="send-button"]',
      '[data-testid="composer-submit-button"]',
      'button[aria-label="Send prompt"]',
      'button[aria-label="Send message"]',
      'button[aria-label="Send"]',
      '[role="button"][aria-label="Send prompt"]',
      '[role="button"][aria-label="Send message"]',
      '[role="button"][aria-label="Send"]'
    ];
    for (const selector of selectors) {
      const candidate = document.querySelector(selector);
      if (isSendButton(candidate) && !isUnavailableControl(candidate))
        return candidate;
    }

    // Prefer a submit control within the same form as the editor.
    const composer = findComposer();
    const form = composer?.closest?.('form, [role="form"]');
    const candidates = form?.querySelectorAll?.('button, [role="button"], input[type="submit"]') ||
      document.querySelectorAll('button, [role="button"], input[type="submit"]');
    return Array.from(candidates || []).find(candidate =>
      isSendButton(candidate) && !isUnavailableControl(candidate)) || null;
  }

  if (window.__EMPTY1_TEST_MODE__)
    window.__EMPTY1_TEST_IS_SEND_BUTTON__ = isSendButton;

  function armSubmission(source) {
    const composer = findComposer();
    if (!composer) return;
    const text = normalizeText(composerText(composer));
    // A blank Send click is not proof of a newly submitted prompt. Allowing an
    // empty pending submission could accidentally authorize lazy-loaded history.
    if (!text) return;

    const now = Date.now();
    const conversation = new URL(location.href).pathname;
    if (pendingSubmissions.some(submission =>
      submission.text === text && submission.href === conversation && now - submission.time < 1500))
      return;

    const assistantNodesAtSend = new Set(
      getMessageNodes().filter(node => roleOf(node) === "assistant"));
    const submissionId = createRequestId("s");
    pendingSubmissions.push({
      submissionId, text, href: new URL(location.href).pathname,
      time: now, source, assistantNodesAtSend
    });
    while (pendingSubmissions.length > 5) pendingSubmissions.shift();
    recordDiagnostic("submission_armed", {
      requestId: submissionId, source, composerLength: text.length,
      existingUserCount: getMessageNodes().filter(node => roleOf(node) === "user").length
    });
    setStatus("ChatGPT send action detected. Matching the new user message…");
  }

  if (window.__EMPTY1_TEST_MODE__) {
    window.__EMPTY1_TEST_PENDING__ = () => pendingSubmissions.map(item => ({
      text: item.text, href: item.href, time: item.time, source: item.source
    }));
  }

  function onDocumentClick(event) {
    const button = event.target?.closest?.('button, [role="button"]') ||
      event.target?.closest?.("button");
    if (!button || isUnavailableControl(button) || !isSendButton(button)) return;
    if (internalResultSendDepth > 0) {
      recordDiagnostic("automated_result_send_ignored", { source: "click" });
      return;
    }
    armSubmission("send-button");
  }

  function onDocumentKeyDown(event) {
    if (event.key !== "Enter" || event.shiftKey || event.isComposing) return;
    const composer = findComposer();
    const target = event.target;
    if (composer && (target === composer || composer.contains?.(target)))
      armSubmission("enter-key");
  }

  function onDocumentSubmit(event) {
    // A programmatic result Send can also activate the composer form.
    if (internalResultSendDepth > 0) return;
    const composer = findComposer();
    if (composer && (event.target === composer || event.target?.contains?.(composer)))
      armSubmission("form-submit");
  }

  function diagnosticDomSnapshot() {
    const nodes = getMessageNodes();
    const attributeNames = [
      "data-message-author-role", "data-conversation-role",
      "data-user-message-bubble", "data-chatgpt-search-unit-key",
      "data-content-search-unit-key", "data-markdown-text-style", "data-testid"
    ];
    return {
      composerFound: !!findComposer(),
      sendButtonFound: !!findSendButton(),
      userCount: nodes.filter(node => roleOf(node) === "user").length,
      assistantCount: nodes.filter(node => roleOf(node) === "assistant").length,
      nodeCount: nodes.length,
      recentNodes: nodes.slice(-8).map(node => {
        const attributes = {};
        for (const name of attributeNames) {
          const value = node.getAttribute?.(name);
          if (value) attributes[name] = String(value).slice(0, 160);
        }
        return {
          tag: String(node.tagName || "").slice(0, 30),
          role: roleOf(node),
          textLength: String(node.innerText || node.textContent || "").length,
          attributes
        };
      })
    };
  }

  function checkHost() {
    recordDiagnostic("healthcheck_started", {});
    setStatus("Extension loaded. Checking browser-to-Windows connection…");
    let completed = false;
    const timeout = setTimeout(() => {
      if (!completed) setStatus("No native-host response. Check the Windows installation and browser native-messaging registration.", true);
    }, 10000);

    try {
      chrome.runtime.sendMessage({ type: "EMPTY1_HEALTHCHECK" }, response => {
        completed = true;
        clearTimeout(timeout);
        const lastError = chrome.runtime.lastError;
        if (lastError) {
          hostReady = false;
          recordDiagnostic("healthcheck_failed", { error: String(lastError.message || lastError).slice(0, 400) });
          setStatus("Extension loaded, but browser messaging failed: " + lastError.message, true);
          return;
        }
        if (!response || response.ok !== true) {
          hostReady = false;
          recordDiagnostic("healthcheck_failed", { error: String(response?.error || "No response").slice(0, 400) });
          setStatus("Extension loaded, but Windows native host failed: " + (response?.error || "No response"), true);
          return;
        }
        hostReady = true;
        recordDiagnostic("healthcheck_passed", {});
        setStatus("Connected to Windows native host. Ready for local requests.");
      });
    } catch (error) {
      completed = true;
      clearTimeout(timeout);
      hostReady = false;
      recordDiagnostic("healthcheck_failed", { error: String(error?.message || error).slice(0, 400) });
      setStatus("Could not start native-host check: " + error.message, true);
    }
  }

  function extractToolCommands(text) {
    const commands = [];
    const markerPattern = /\[\[\s*EMPTY1_TOOL\b\s*/g;
    let match;
    while ((match = markerPattern.exec(text)) !== null) {
      let jsonStart = markerPattern.lastIndex;
      while (jsonStart < text.length && /\s/.test(text[jsonStart])) jsonStart++;
      if (text[jsonStart] !== "{") {
        markerPattern.lastIndex = jsonStart + 1;
        continue;
      }

      let depth = 0, inString = false, escaped = false, jsonEnd = -1;
      for (let i = jsonStart; i < text.length; i++) {
        const character = text[i];
        if (inString) {
          if (escaped) escaped = false;
          else if (character === "\\") escaped = true;
          else if (character === '"') inString = false;
          continue;
        }
        if (character === '"') inString = true;
        else if (character === "{") depth++;
        else if (character === "}") {
          depth--;
          if (depth === 0) { jsonEnd = i; break; }
        }
      }
      if (jsonEnd < 0) break;
      let markerEnd = jsonEnd + 1;
      while (markerEnd < text.length && /\s/.test(text[markerEnd])) markerEnd++;
      if (text.slice(markerEnd, markerEnd + 2) !== "]]") {
        markerPattern.lastIndex = jsonEnd + 1;
        continue;
      }

      const jsonText = text.slice(jsonStart, jsonEnd + 1);
      try {
        const command = JSON.parse(jsonText);
        if (command && typeof command === "object" && !Array.isArray(command) &&
            typeof command.action === "string" && command.action.trim()) {
          commands.push({ key: "tool:" + jsonText, command });
        } else {
          recordDiagnostic("marker_rejected_schema", {
            reason: "Expected a JSON object with a non-empty action."
          });
          setStatus("Found an invalid EMPTY1 tool request. Nothing was run.", true);
        }
      } catch (error) {
        console.error("[EMPTY1] Invalid development-tool request JSON:", error);
        recordDiagnostic("marker_invalid_json", {
          error: String(error?.message || error).slice(0, 300)
        });
        setStatus("Found a malformed EMPTY1 tool request. Nothing was run.", true);
      }
      markerPattern.lastIndex = markerEnd + 2;
    }
    return commands;
  }

  function parseCommands(text) {
    const commands = extractToolCommands(text);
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

  function submissionMatches(submission, userNode) {
    if (submission.href !== new URL(location.href).pathname) return false;
    const actual = normalizeText(userNode.innerText || userNode.textContent || "");
    if (!submission.text) return true;
    if (actual === submission.text) return true;
    if (submission.text.length >= 8 && actual.includes(submission.text)) return true;
    return actual.length >= 8 && submission.text.includes(actual);
  }

  function findSendAuthorizedUser(submissions, unseenUsers, users, knownUsers, messages, now) {
    // ChatGPT can render the submitted bubble with labels/formatting that differ
    // from the editor's text. If exact matching fails, accept only the newest
    // transcript user node, and only shortly after a real non-empty Send/Enter
    // event. Older/lazy-loaded history cannot satisfy this fallback.
    if (!unseenUsers.length || !users.length) return null;
    const candidate = users[users.length - 1];
    if (!unseenUsers.includes(candidate)) return null;

    let latestKnownIndex = -1;
    for (let i = 0; i < messages.length; i++) {
      if (roleOf(messages[i]) === "user" && knownUsers.has(messages[i]))
        latestKnownIndex = i;
    }
    if (messages.indexOf(candidate) <= latestKnownIndex) return null;

    for (let i = submissions.length - 1; i >= 0; i--) {
      const submission = submissions[i];
      if (submission.href !== new URL(location.href).pathname) continue;
      const age = now - submission.time;
      if (age < 0 || age > SEND_FALLBACK_WINDOW_MS) continue;
      return { submissionIndex: i, userNode: candidate };
    }
    return null;
  }

  function isNewConversationRouteTransition(previousPath, nextPath) {
    // Standard chats use /c/<id>; custom-GPT chats use
    // /g/<gpt-id>/c/<id>. In both cases, the new conversation path is the
    // previous non-conversation route followed by /c/<id>.
    const conversationMarker = nextPath.indexOf("/c/");
    if (conversationMarker < 0) return false;
    const nextBase = nextPath.slice(0, conversationMarker).replace(/\/+$/, "");
    const previousBase = previousPath === "/"
      ? ""
      : previousPath.replace(/\/+$/, "");
    return nextBase === previousBase;
  }

  function scanMessages() {
    const currentPath = new URL(location.href).pathname;
    if (activeConversation !== currentPath) {
      const previousPath = activeConversation;
      const nextPath = currentPath;
      const newConversationWasCreated = isNewConversationRouteTransition(previousPath, nextPath);
      const routeMessages = getMessageNodes();
      if (newConversationWasCreated) {
        // ChatGPT assigns a conversation ID after accepting the first submitted message.
        for (const submission of pendingSubmissions) submission.href = currentPath;

        // If the user node and assistant placeholder arrive in one DOM update,
        // identify the pending user node before classifying assistant history.
        if (!activeUser) {
          const submittedUser = routeMessages.find(node =>
            roleOf(node) === "user" &&
            pendingSubmissions.some(submission => submissionMatches(submission, node)));
          if (submittedUser) {
            activeUser = submittedUser;
            activeUserText = normalizeText(submittedUser.innerText || submittedUser.textContent || "");
          }
        }

        // Preserve a matched first user turn if the URL changes after its DOM node
        // was inserted. If React replaced the node during routing, remap by prompt.
        if (activeUser && !routeMessages.includes(activeUser) && activeUserText) {
          const replacement = routeMessages.find(node =>
            roleOf(node) === "user" &&
            normalizeText(node.innerText || node.textContent || "") === activeUserText);
          if (replacement) {
            activeUser = replacement;
          } else {
            pendingSubmissions.push({
              submissionId: createRequestId("s"),
              text: activeUserText,
              href: currentPath,
              time: Date.now(),
              source: "route-transition",
              assistantNodesAtSend: activeAssistantNodesAtSend
            });
            activeUser = null;
            activeUserText = "";
          }
        }
      } else {
        pendingSubmissions.length = 0;
        activeUser = null;
        activeUserText = "";
        activeAssistantNodesAtSend = new Set();
        activeTurnCommandKeys.clear();
        overflowQueuedForTurn = false;
      }
      activeConversation = currentPath;
      const activeUserIndexAtRoute = activeUser ? routeMessages.indexOf(activeUser) : -1;
      // During the first route transition, ChatGPT may render the new user
      // bubble with a non-matching attachment label. Keep only the newest
      // route user eligible for the recent real-Send fallback matcher.
      const newestRouteUser = newConversationWasCreated && pendingSubmissions.length > 0
        ? [...routeMessages].reverse().find(node => roleOf(node) === "user")
        : null;
      for (let i = 0; i < routeMessages.length; i++) {
        const node = routeMessages[i];
        const role = roleOf(node);
        if (role === "user" && node !== activeUser &&
            node !== newestRouteUser &&
            !pendingSubmissions.some(submission => submissionMatches(submission, node)))
          knownUsers.add(node);
        // A response placeholder can be inserted before ChatGPT finishes adding
        // the submitted user bubble. While a real submission is pending, do not
        // classify assistant nodes as history unless they are before a matched user.
        if (role === "assistant" &&
            (activeUserIndexAtRoute >= 0
              ? i < activeUserIndexAtRoute
              : pendingSubmissions.length === 0))
          baselineAssistants.add(node);
      }
    }

    const messages = getMessageNodes();
    const users = messages.filter(node => roleOf(node) === "user");
    const unseenUsers = users.filter(node => !knownUsers.has(node));
    const now = Date.now();

    for (let i = pendingSubmissions.length - 1; i >= 0; i--) {
      const submission = pendingSubmissions[i];
      if (now - submission.time > SUBMISSION_MATCH_TIMEOUT_MS || submission.href !== currentPath) {
        const existedAtSend = submission.assistantNodesAtSend || new Set();
        for (const node of messages) {
          if (roleOf(node) === "assistant" && !existedAtSend.has(node))
            baselineAssistants.add(node);
        }
        pendingSubmissions.splice(i, 1);
        recordDiagnostic("submission_match_timeout", {
          requestId: submission.submissionId, source: submission.source,
          ageMs: now - submission.time, dom: diagnosticDomSnapshot()
        });
        setStatus("A submitted message was not matched to a new chat bubble within 60 seconds. No local request was run.", true);
      }
    }

    let matchedSubmission = null;
    let matchedUser = null;
    for (let i = pendingSubmissions.length - 1; i >= 0 && !matchedUser; i--) {
      const submission = pendingSubmissions[i];
      for (let j = unseenUsers.length - 1; j >= 0; j--) {
        if (submissionMatches(submission, unseenUsers[j])) {
          matchedSubmission = i;
          matchedUser = unseenUsers[j];
          break;
        }
      }
    }

    if (!matchedUser) {
      const fallback = findSendAuthorizedUser(
        pendingSubmissions, unseenUsers, users, knownUsers, messages, now);
      if (fallback) {
        matchedSubmission = fallback.submissionIndex;
        matchedUser = fallback.userNode;
      }
    }

    if (matchedUser) {
      const matchedSubmissionDetails = pendingSubmissions[matchedSubmission];
      pendingSubmissions.splice(matchedSubmission, 1);
      recordDiagnostic("submission_matched", {
        requestId: matchedSubmissionDetails?.submissionId || null,
        source: matchedSubmissionDetails?.source || null,
        matchKind: matchedSubmissionDetails && submissionMatches(matchedSubmissionDetails, matchedUser)
          ? "text-match" : "recent-send-fallback",
        ageMs: matchedSubmissionDetails ? now - matchedSubmissionDetails.time : null,
        dom: diagnosticDomSnapshot()
      });
      for (const node of unseenUsers) knownUsers.add(node);
      activeUser = matchedUser;
      activeUserText = normalizeText(activeUser.innerText || activeUser.textContent || "");
      activeAssistantNodesAtSend = matchedSubmissionDetails?.assistantNodesAtSend || new Set();
      activeTurnCommandKeys.clear();
      overflowQueuedForTurn = false;
      // Every assistant node already present at the Send event belongs to
      // prior conversation history, even if React later reuses or reorders it.
      for (const node of matchedSubmissionDetails?.assistantNodesAtSend || [])
        baselineAssistants.add(node);
      setStatus("New submitted user message confirmed. Watching its assistant response…");
    } else if (pendingSubmissions.length) {
      // Delayed history inserted above the latest known user is old conversation.
      let latestKnownIndex = -1;
      for (let i = 0; i < users.length; i++) {
        if (knownUsers.has(users[i])) latestKnownIndex = i;
      }
      for (const node of unseenUsers) {
        if (users.indexOf(node) <= latestKnownIndex) knownUsers.add(node);
      }
    } else if (unseenUsers.length) {
      // DOM hydration and lazy-loaded history are not new user submissions.
      const activeIndex = activeUser ? messages.indexOf(activeUser) : -1;
      const containsNewTurnAfterActive = unseenUsers.some(node => messages.indexOf(node) > activeIndex);
      for (const node of unseenUsers) knownUsers.add(node);

      if (containsNewTurnAfterActive) {
        activeUser = null;
        activeUserText = "";
        activeAssistantNodesAtSend = new Set();
        for (const node of messages) {
          if (roleOf(node) === "assistant") baselineAssistants.add(node);
        }
      }
    }

    // The previous turn can remain active while ChatGPT renders the next
    // assistant placeholder before adding the new user bubble. Never scan for
    // commands until that real Send event has been paired with its user node.
    if (pendingSubmissions.length > 0) return;

    if (!activeUser) {
      // Do not mark newly appearing assistant nodes as old history while a
      // submitted prompt is still waiting to be matched. ChatGPT can insert its
      // response placeholder first and the user bubble in a later DOM update.
      if (pendingSubmissions.length === 0) {
        for (const node of messages) {
          if (roleOf(node) === "assistant") baselineAssistants.add(node);
        }
      }
      return;
    }

    const activeUserIndex = messages.indexOf(activeUser);
    if (activeUserIndex < 0) return;

    for (let i = 0; i < messages.length; i++) {
      const node = messages[i];
      if (roleOf(node) !== "assistant" || i <= activeUserIndex || baselineAssistants.has(node))
        continue;

      let processed = processedByMessage.get(node);
      if (!processed) {
        processed = new Set();
        processedByMessage.set(node, processed);
      }

      const text = node.innerText || node.textContent || "";
      for (const item of parseCommands(text)) {
        if (processed.has(item.key) || activeTurnCommandKeys.has(item.key)) continue;
        processed.add(item.key);
        activeTurnCommandKeys.add(item.key);
        execute(item.command);
      }
    }
  }

  function execute(command) {
    const requestId = createRequestId("r");
    if (commandQueue.length >= 20) {
      if (!overflowQueuedForTurn) {
        overflowQueuedForTurn = true;
        commandQueue.push({
          requestId,
          error: "Too many EMPTY1 requests were included in one assistant response. The extra request was rejected; earlier queued requests were preserved.",
          conversationPath: new URL(location.href).pathname
        });
        setStatus("Tool request limit reached. Extra request will be reported to ChatGPT.", true);
        drainCommandQueue();
      }
      return;
    }

    commandQueue.push({
      requestId, command,
      conversationPath: new URL(location.href).pathname
    });
    recordDiagnostic("marker_queued", {
      requestId, action: String(command?.action || "").toLowerCase()
    });
    drainCommandQueue();
  }

  function nativeCommandTimeoutMs(action, command) {
    const background = action === "start" || command.background === true || command.Background === true;
    if (background) return 30000;

    if (["run", "build", "test", "debug"].includes(action)) {
      const requested = command.timeoutMs ?? command.TimeoutMs ?? 60000;
      const duration = Number.isFinite(Number(requested))
        ? Math.min(600000, Math.max(1000, Number(requested)))
        : 60000;
      return duration + 15000;
    }

    if (["copy", "move", "delete", "list", "search"].includes(action)) return 300000;
    if (action === "read") return 120000;
    if (action === "ping") return 15000;
    return 60000;
  }

  function drainCommandQueue() {
    if (commandInFlight || commandQueue.length === 0) return;

    const entry = commandQueue.shift();
    const command = entry.command;
    const requestId = entry.requestId || createRequestId("r");
    const action = String(command?.action || "validation").toLowerCase();
    const pathActions = ["read", "list", "search", "write", "create", "update", "replace", "edit", "patch", "copy", "move", "delete", "mkdir"];

    const complete = delivered => {
      commandInFlight = false;
      if (!delivered) commandQueue.length = 0;
      if (commandQueue.length) {
        if (window.__EMPTY1_TEST_MODE__) drainCommandQueue();
        else setTimeout(drainCommandQueue, 0);
      }
    };

    const returnResult = (payload, isError = false) => {
      if (isError) setStatus(payload, true);
      if (window.__EMPTY1_TEST_MODE__) {
        complete(true);
        return;
      }
      submitResult(payload + "\nEMPTY1_REQUEST_ID: " + requestId,
        entry.conversationPath, requestId, complete);
    };

    if (entry.conversationPath !== new URL(location.href).pathname) {
      setStatus("Queued EMPTY1 request was not run because the conversation changed.", true);
      complete(false);
      return;
    }

    if (entry.error) {
      returnResult([
        "[EMPTY1 TOOL RESULT]",
        "Operation: request validation",
        entry.error
      ].join("\n"), true);
      return;
    }

    if (pathActions.includes(action) && !command.path) {
      returnResult([
        "[EMPTY1 TOOL RESULT]",
        "Operation: " + action,
        "Request rejected: a non-empty absolute path is required. Nothing was run."
      ].join("\n"), true);
      return;
    }

    commandInFlight = true;
    const nativeStartedAt = Date.now();
    const nativeTimeoutMs = nativeCommandTimeoutMs(action, command);
    recordDiagnostic("native_request_started", {
      requestId, action, timeoutMs: nativeTimeoutMs,
      path: typeof command.path === "string" ? command.path.slice(0, 500) : null
    });
    setStatus("Detected " + action + " request. Contacting Windows…");

    let responseHandled = false;
    const nativeTimeout = setTimeout(() => {
      if (responseHandled) return;
      responseHandled = true;
      recordDiagnostic("native_request_timeout", {
        requestId, action, timeoutMs: nativeTimeoutMs,
        durationMs: Date.now() - nativeStartedAt
      });
      returnResult([
        "[EMPTY1 TOOL RESULT]",
        "Operation: " + action,
        "No response arrived from the Windows native host within " +
          nativeTimeoutMs.toLocaleString() + " ms.",
        "The operation may still be running. EMPTY1 did not retry it automatically to avoid duplicate work."
      ].join("\n"), true);
    }, nativeTimeoutMs);

    try {
      chrome.runtime.sendMessage({ type: "EMPTY1_TOOL", command, requestId }, response => {
        if (responseHandled) return;
        responseHandled = true;
        clearTimeout(nativeTimeout);

        const lastError = chrome.runtime.lastError;
        if (lastError) {
          recordDiagnostic("native_messaging_error", {
            requestId, action, durationMs: Date.now() - nativeStartedAt,
            error: String(lastError.message || lastError).slice(0, 500)
          });
          returnResult([
            "[EMPTY1 TOOL RESULT]",
            "Operation: " + action,
            "Extension/native messaging error: " + lastError.message
          ].join("\n"), true);
          return;
        }
        if (!response) {
          recordDiagnostic("native_empty_response", {
            requestId, action, durationMs: Date.now() - nativeStartedAt
          });
          returnResult([
            "[EMPTY1 TOOL RESULT]",
            "Operation: " + action,
            "The Windows native host returned no response."
          ].join("\n"), true);
          return;
        }

        recordDiagnostic("native_response_received", {
          requestId, action, durationMs: Date.now() - nativeStartedAt,
          ok: response.ok !== false, resultId: response.resultId || null,
          resultChars: JSON.stringify(response).length,
          error: response.error ? String(response.error).slice(0, 500) : null
        });
        if (response.ok === false && response.error)
          setStatus("Windows operation failed: " + response.error, true);
        else
          setStatus("Windows completed " + action + ". Returning the actual result to ChatGPT…");

        returnResult([
          "[EMPTY1 TOOL RESULT]",
          "Operation: " + action,
          "This is the actual result returned by the local Windows program.",
          JSON.stringify(response, null, 2)
        ].join("\n"));
      });
    } catch (error) {
      if (responseHandled) return;
      responseHandled = true;
      clearTimeout(nativeTimeout);
      recordDiagnostic("background_message_error", {
        requestId, action, durationMs: Date.now() - nativeStartedAt,
        error: String(error?.message || error).slice(0, 500)
      });
      returnResult([
        "[EMPTY1 TOOL RESULT]",
        "Operation: " + action,
        "Could not contact the extension background service: " + error.message
      ].join("\n"), true);
    }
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
    return normalizeText(composerText(composer)) === normalizeText(text);
  }

  function isAssistantGenerating() {
    return !!(
      document.querySelector('[data-testid="stop-button"]') ||
      document.querySelector('button[aria-label*="Stop generating" i]') ||
      document.querySelector('button[aria-label*="Stop streaming" i]') ||
      document.querySelector('button[title*="Stop generating" i]')
    );
  }

  function submitResult(text, expectedConversationPath, requestId, onComplete) {
    const startedAt = Date.now();
    const deadline = startedAt + RESULT_READY_TIMEOUT_MS;
    let completed = false;
    recordDiagnostic("result_delivery_started", { requestId, resultChars: text.length });

    function finish(statusMessage, isError, delivered, stage) {
      if (completed) return;
      completed = true;
      recordDiagnostic(delivered ? "result_delivery_confirmed" : "result_delivery_failed", {
        requestId, stage, delivered: !!delivered, durationMs: Date.now() - startedAt,
        dom: delivered ? undefined : diagnosticDomSnapshot(),
        error: isError ? statusMessage : null
      });
      setStatus(statusMessage, !!isError);
      onComplete?.(!!delivered);
    }

    function sameConversation() {
      return new URL(location.href).pathname === expectedConversationPath;
    }

    function attempt() {
      if (!sameConversation()) {
        finish("Operation returned, but the conversation changed. The result was not sent to a different chat.", true, false, "conversation-changed");
        return;
      }
      if (Date.now() >= deadline) {
        finish("Operation returned, but ChatGPT did not become ready to receive the result within 90 seconds. Nothing was sent.", true, false, "composer-ready-timeout");
        return;
      }
      if (isAssistantGenerating()) {
        setTimeout(attempt, 300);
        return;
      }

      const composer = findComposer();
      if (!composer) {
        setTimeout(attempt, 300);
        return;
      }
      const disabled = composer.disabled ||
        composer.getAttribute?.("aria-disabled") === "true" ||
        composer.getAttribute?.("contenteditable") === "false";
      if (disabled || composerText(composer).trim()) {
        setTimeout(attempt, 400);
        return;
      }

      if (!insertIntoComposer(composer, text)) {
        finish("Operation returned, but ChatGPT rejected the result text. Result was not sent.", true, false, "composer-insert-failed");
        return;
      }

      const sendDeadline = deadline;
      function waitForSendButton() {
        if (!sameConversation()) {
          finish("Conversation changed while the result was being prepared. The result was left unsent.", true, false, "conversation-changed-before-send");
          return;
        }
        const sendButton = findSendButton();
        if (!sendButton || sendButton.disabled) {
          if (Date.now() < sendDeadline) {
            setTimeout(waitForSendButton, 200);
          } else {
            finish("Result is in the message box, but ChatGPT's Send button did not become available within 90 seconds. Nothing was clicked.", true, false, "send-button-timeout");
          }
          return;
        }

        const messagesBeforeResultSend = getMessageNodes();
        const previousUserNodes = new Set(
          messagesBeforeResultSend.filter(node => roleOf(node) === "user"));
        const previousAssistantNodes = new Set(
          messagesBeforeResultSend.filter(node => roleOf(node) === "assistant"));
        internalResultSendDepth++;
        try {
          sendButton.click();
        } finally {
          // DOM click and its default form-submit activation are synchronous.
          internalResultSendDepth--;
        }
        recordDiagnostic("result_send_clicked", { requestId, userCountBefore: previousUserNodes.size });

        const confirmDeadline = Date.now() + RESULT_CONFIRM_TIMEOUT_MS;
        function confirmSend() {
          if (!sameConversation()) {
            finish("Conversation changed after Send was clicked. Delivery could not be confirmed.", true, false, "conversation-changed-after-send");
            return;
          }
          const users = getMessageNodes().filter(node => roleOf(node) === "user");
          const requestToken = "EMPTY1_REQUEST_ID: " + requestId;
          const resultUser = users.find(node => {
            const renderedText = normalizeText(node.innerText || node.textContent || "");
            return (!previousUserNodes.has(node) && renderedText.includes("[EMPTY1 TOOL RESULT]")) ||
              renderedText.includes(requestToken);
          });
          if (resultUser) {
            // A confirmed tool-result bubble is a trusted continuation turn.
            // Do not rely on the ordinary Send listener to adopt it as user input.
            knownUsers.add(resultUser);
            const currentMessages = getMessageNodes();
            const resultUserIndex = currentMessages.indexOf(resultUser);
            const currentActiveUserIndex = activeUser ? currentMessages.indexOf(activeUser) : -1;
            if (currentActiveUserIndex <= resultUserIndex) {
              activeUser = resultUser;
              activeUserText = normalizeText(resultUser.innerText || resultUser.textContent || "");
              activeAssistantNodesAtSend = previousAssistantNodes;
              activeTurnCommandKeys.clear();
              overflowQueuedForTurn = false;

              // An earlier mutation scan may have baselined a response placeholder
              // inserted after this result. Restore its eligibility using the
              // assistant snapshot captured immediately before the automated Send.
              for (const node of previousAssistantNodes) baselineAssistants.add(node);
              for (let i = resultUserIndex + 1; i < currentMessages.length; i++) {
                const node = currentMessages[i];
                if (roleOf(node) === "assistant" && !previousAssistantNodes.has(node))
                  baselineAssistants.delete(node);
              }
              recordDiagnostic("result_turn_activated", {
                requestId, assistantSnapshotCount: previousAssistantNodes.size,
                resultUserIndex
              });
            } else {
              recordDiagnostic("result_turn_superseded", {
                requestId, resultUserIndex, currentActiveUserIndex
              });
            }
            finish("Tool result was returned to ChatGPT and confirmed in the conversation.", false, true, "new-user-bubble");
            return;
          }
          if (Date.now() < confirmDeadline) {
            setTimeout(confirmSend, 300);
          } else {
            finish("Send was clicked, but the returned result did not appear as a chat message within 60 seconds. Delivery was not confirmed.", true, false, "result-bubble-timeout");
          }
        }
        setTimeout(confirmSend, 300);
      }
      setTimeout(waitForSendButton, 200);
    }

    attempt();
  }

  // Baseline whatever the page initially contains. New DOM nodes alone never
  // authorize a request: the user must also have submitted the matching prompt.
  for (const node of getMessageNodes()) {
    const role = roleOf(node);
    if (role === "user") knownUsers.add(node);
    if (role === "assistant") baselineAssistants.add(node);
  }

  document.addEventListener("click", onDocumentClick, true);
  document.addEventListener("keydown", onDocumentKeyDown, true);
  document.addEventListener("submit", onDocumentSubmit, true);

  const observer = new MutationObserver(scanMessages);
  observer.observe(document.documentElement, { childList: true, subtree: true, characterData: true });
  window.setInterval(scanMessages, MESSAGE_SCAN_FALLBACK_MS);

  recordDiagnostic("bridge_loaded", {
    host: location.hostname,
    scanFallbackMs: MESSAGE_SCAN_FALLBACK_MS,
    submissionTimeoutMs: SUBMISSION_MATCH_TIMEOUT_MS,
    resultReadyTimeoutMs: RESULT_READY_TIMEOUT_MS,
    resultConfirmTimeoutMs: RESULT_CONFIRM_TIMEOUT_MS
  });
  console.info("[EMPTY1] Development bridge loaded:", location.href);
  checkHost();
  scanMessages();
})();