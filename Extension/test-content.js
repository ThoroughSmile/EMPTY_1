"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const source = fs.readFileSync(__dirname + "/content.js", "utf8");

const messages = [], sent = [], intervals = [], statusNodes = [], listeners = {}, timerCallbacks = [];
let suppressNextToolResponse = false;
let lateNativeCallback = null;
const body = { appendChild(node) { statusNodes.push(node); node.isConnected = true; } };
function message(role, text) {
  return {
    innerText:text||"", textContent:text||"", isConnected:true,
    getAttribute(name) { return name === "data-message-author-role" ? role : null; }
  };
}
const composer = {
  innerText:"", textContent:"", value:"",
  focus(){},
  contains(node){return node===this;},
  dispatchEvent(){},
  getAttribute(){return null;}
};
const sendButton = {
  disabled:false,
  getAttribute(name){return name==="data-testid" ? "send-button" : null;},
  closest(selector){return selector==="button" ? this : null;},
  click(){}
};
const document = {
  body, documentElement:{}, getElementById(){return null;},
  createElement(){return {style:{},setAttribute(){},textContent:"",id:"",isConnected:true};},
  querySelector(selector) {
    if (selector.includes("prompt-textarea") || selector.includes('[contenteditable="true"]')) return composer;
    if (selector === '[data-testid="send-button"]') return sendButton;
    return null;
  },
  querySelectorAll(selector) {
    if (selector === "[data-message-author-role]") return messages;
    if (selector === '[data-message-author-role="user"]') return messages.filter(n=>n.getAttribute("data-message-author-role")==="user");
    if (selector === "button") return [sendButton];
    return [];
  },
  addEventListener(name, callback) { (listeners[name] ||= []).push(callback); },
  execCommand(command, showUI, text){composer.innerText=text;composer.textContent=text;return true;}
};
class FakeMutationObserver { constructor(callback){this.callback=callback;} observe(){} }
class FakeInputEvent {}
class FakeTextArea {}
const window = {__EMPTY1_TEST_MODE__:true,setInterval(callback){intervals.push(callback);return intervals.length;}};
const chrome = {runtime:{
  lastError:null,
  sendMessage(request,callback){
    sent.push(request);
    if(request.type==="EMPTY1_HEALTHCHECK") callback({ok:true,content:"ready"});
    else if(request.type==="EMPTY1_DIAGNOSTIC") callback({ok:true});
    else if(request.type==="EMPTY1_TOOL") {
      if (suppressNextToolResponse) {
        suppressNextToolResponse = false;
        lateNativeCallback = callback;
      } else callback({ok:true,content:"fixture result"});
    }
  }
}};
const context = {
  window,document,chrome,location:{href:"https://chatgpt.com/c/test"},
  MutationObserver:FakeMutationObserver,console:{info(){},error(){}},
  setTimeout(callback, delay){timerCallbacks.push({callback,delay,cleared:false});return timerCallbacks.length;},
  clearTimeout(id){if(timerCallbacks[id-1]) timerCallbacks[id-1].cleared=true;},Date,URL,InputEvent:FakeInputEvent,
  HTMLTextAreaElement:FakeTextArea
};
messages.push(message("user","Old prompt"),message("assistant",'[[EMPTY1_READ C:\\old\\one.txt]]'));
vm.runInNewContext(source,context,{filename:"content.js"});
assert.equal(intervals.length,1);
assert.ok(sent.some(item=>item.type==="EMPTY1_HEALTHCHECK"),"The bridge should issue its native-host health check.");
assert.equal(statusNodes.length,1);
assert.equal(listeners.click.length,1);
assert.equal(listeners.keydown.length,1);
assert.equal(listeners.submit.length,1);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,0,"Existing history markers must never run");

// The transcript can hydrate after the extension loads. DOM insertion is not a user submission.
messages.push(message("user","Delayed old prompt"));
messages.push(message("assistant",'[[EMPTY1_READ D:\\old\\delayed.txt]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,0,"Late-loaded history must be baselined, not executed");

// A blank Send/form event cannot authorize arbitrary later transcript nodes.
listeners.click[0]({target:sendButton});
listeners.submit[0]({target:{contains(node){return node===composer;}}});
assert.equal(window.__EMPTY1_TEST_PENDING__().length,0,
  "Blank submit events must not create pending authorizations.");

const resendButton = {
  disabled:false,
  getAttribute(name){return name==="aria-label" ? "Resend response" : null;},
  closest(selector){return selector==="button" ? this : null;}
};
composer.innerText="A draft must not make Resend look like Send";
composer.textContent=composer.innerText;
listeners.click[0]({target:resendButton});
assert.equal(window.__EMPTY1_TEST_PENDING__().length,0,
  "Clicking a Resend button must not authorize a new user turn.");
assert.equal(window.__EMPTY1_TEST_IS_SEND_BUTTON__(resendButton),false,
  "The Send selector must reject labels beginning with Resend.");
assert.equal(window.__EMPTY1_TEST_IS_SEND_BUTTON__({
  getAttribute(name){return name==="aria-label" ? "Send message" : null;}
}),true,"Accessible Send labels must remain supported.");
assert.equal(window.__EMPTY1_TEST_IS_SEND_BUTTON__({
  getAttribute(name){return name==="aria-label" ? "Send feedback" : null;}
}),false,"A button whose label only starts with Send must not be mistaken for the composer Send action.");

// A genuine click on ChatGPT Send is paired with the new user message content.
composer.innerText="Read the requested file";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
const pendingAfterFirstClick = window.__EMPTY1_TEST_PENDING__();
listeners.click[0]({target:sendButton}); // Duplicate click event for the same submitted prompt.
const pendingAfterDuplicateClick = window.__EMPTY1_TEST_PENDING__();
assert.equal(pendingAfterFirstClick.length,1,"First Send click should create exactly one pending submission");
assert.equal(pendingAfterDuplicateClick.length,1,
  "A second Send event for the same prompt should not create a second pending submission");
const newUser=message("user","Read the requested file");
messages.push(newUser);
intervals[0]();
const placeholder=message("assistant","");
messages.push(placeholder);
intervals[0]();
placeholder.innerText='[[EMPTY1_TOOL {"action":"read","path":"D:\\\\AI\\\\model_playground\\\\bot.py.txt"}]]';
placeholder.textContent=placeholder.innerText;
intervals[0]();
assert.equal(window.__EMPTY1_TEST_PENDING__().length,0,"Matched user turn must consume its pending submission");
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,1,"New assistant placeholder after a matched submission must be scanned");
assert.equal(sent.find(x=>x.type==="EMPTY1_TOOL").command.path,"D:\\AI\\model_playground\\bot.py.txt");

// Regression: in an existing chat, the previous active user turn must not
// authorize a new assistant placeholder while the next Send is still unmatched.
composer.innerText="Read the next file";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
const nextTurnPlaceholder = message("assistant",'[[EMPTY1_READ D:\\\\AI\\\\next-turn-placeholder.txt]]');
messages.push(nextTurnPlaceholder);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,1,
  "A previous active turn must not run commands from an unpaired next-turn placeholder");
messages.splice(messages.indexOf(nextTurnPlaceholder),0,message("user","Read the next file"));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,2,
  "The next-turn placeholder must execute once its new user bubble is matched");

// If a Send never produces a matchable user bubble, assistant nodes created
// during that pending window are permanently disqualified when the pending
// authorization expires. The previous active user must not claim them later.
composer.innerText="Unmatched prompt that never appears";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
const expiredPlaceholder = message("assistant",'[[EMPTY1_READ D:\\\\AI\\\\expired-placeholder.txt]]');
messages.push(expiredPlaceholder);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,2,
  "An unmatched pending Send must block new assistant placeholders");
const realNow = Date.now;
Date.now = () => realNow() + 31001;
intervals[0]();
Date.now = realNow;
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,2,
  "An expired unmatched Send must never let its assistant placeholder run under the previous active user");

// A later same-text user message without a matching send event must not reuse the prior active turn.
messages.push(message("user","Read the requested file"));
messages.push(message("assistant",'[[EMPTY1_READ D:\\unsent-duplicate.txt]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,2,
  "Duplicate click events must not leave stale pending submissions");

// Older history inserted above the active turn must not run.
messages.splice(0,0,message("user","Older lazy-loaded user"));
messages.splice(1,0,message("assistant",'[[EMPTY1_READ D:\\old\\lazy.txt]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,2,"Older lazy-loaded history must never execute");

// A second turn submitted with Enter must also match by composer text.
composer.innerText="Read the latest log";
composer.textContent=composer.innerText;
listeners.keydown[0]({key:"Enter",shiftKey:false,isComposing:false,target:composer});
// Query-string/model changes do not change the conversation identity.
context.location.href="https://chatgpt.com/c/test?model=changed";
messages.push(message("user","Read the latest log"));
messages.push(message("assistant",'[[EMPTY1_READ D:\\AI\\logs\\latest.log :: 20-40]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,3);
const second=sent.filter(x=>x.type==="EMPTY1_TOOL")[2].command;
assert.equal(second.path,"D:\\AI\\logs\\latest.log");
assert.equal(second.startLine,20);
assert.equal(second.endLine,40);

// ChatGPT can change "/" to "/c/<id>" after the first user DOM node is already present.
messages.length=0;
context.location.href="https://chatgpt.com/";
intervals[0]();
composer.innerText="New conversation first prompt";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
messages.push(message("user","New conversation first prompt"));
intervals[0]();
context.location.href="https://chatgpt.com/c/new-conversation";
intervals[0]();
messages.push(message("assistant",'[[EMPTY1_READ D:\\AI\\new-thread.txt]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,4,
  "A matched first user turn must survive ChatGPT assigning a conversation URL");

// It must also handle routing before the first user node is inserted.
messages.length=0;
context.location.href="https://chatgpt.com/";
intervals[0]();
composer.innerText="Another first prompt";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
context.location.href="https://chatgpt.com/c/another-new-conversation";
const batchedUser = message("user","Another first prompt");
const batchedAssistant = message("assistant","");
messages.push(batchedUser,batchedAssistant);
intervals[0](); // Both new message nodes arrive with the route transition.
batchedAssistant.innerText='[[EMPTY1_READ D:\\AI\\another-thread.txt]]';
batchedAssistant.textContent=batchedAssistant.innerText;
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,5,
  "A pending first prompt and its assistant placeholder must be recognized in the same route-change batch");

// Regression: ChatGPT can match the original first user bubble, then replace
// it during the "/" to "/c/<id>" transition with decorated text. The route
// fallback must retain the assistant-node snapshot captured at the real Send.
messages.length=0;
context.location.href="https://chatgpt.com/";
intervals[0]();
composer.innerText="First prompt whose bubble will be replaced";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
const originalFirstUser = message("user","First prompt whose bubble will be replaced");
messages.push(originalFirstUser);
intervals[0]();
context.location.href="https://chatgpt.com/c/replaced-first-user";
const decoratedFirstUser = message("user","File attachment: replaced.txt");
const replacedFirstAssistant = message("assistant",'[[EMPTY1_READ D:\\\\AI\\\\replaced-first-user.txt]]');
messages.splice(messages.indexOf(originalFirstUser),1,decoratedFirstUser,replacedFirstAssistant);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,6,
  "A replaced/decorated first-turn user node must not cause the new assistant placeholder to be baselined");

// Regression: the response placeholder may be inserted before the user
// bubble is rendered. Keep it eligible until the pending Send is matched.
messages.length=0;
context.location.href="https://chatgpt.com/c/assistant-placeholder-first";
intervals[0]();
composer.innerText="Read after placeholder insertion";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
const earlyPlaceholder = message("assistant",'[[EMPTY1_READ D:\\\\AI\\\\early-placeholder.txt]]');
messages.push(earlyPlaceholder);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,6,
  "An assistant placeholder must not execute before the submitted user is matched");
messages.splice(messages.indexOf(earlyPlaceholder),0,message("user","Read after placeholder insertion"));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,7,
  "An assistant placeholder inserted before its user bubble must remain eligible after the user is matched");

// Regression: the same ordering can occur on the first turn when ChatGPT
// changes the route and decorates the rendered user bubble.
messages.length=0;
context.location.href="https://chatgpt.com/";
intervals[0]();
composer.innerText="Read the first local file";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
context.location.href="https://chatgpt.com/c/first-turn-placeholder-first";
const firstTurnUser = message("user","File attachment: context.txt");
const firstTurnAssistant = message("assistant",'[[EMPTY1_READ D:\\\\AI\\\\first-turn-placeholder.txt]]');
messages.push(firstTurnUser,firstTurnAssistant);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,8,
  "A decorated first-turn user bubble and assistant placeholder must be matched before the route transition baselines assistants");

// When ChatGPT's rendered user bubble differs from the editor text, a real
// recent non-empty Send event may match only the newest previously unseen user node.
messages.length=0;
context.location.href="https://chatgpt.com/c/rendered-message-fallback";
intervals[0]();
composer.innerText="Read this local file";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
messages.push(message("user","Read this local file (attachment: notes.txt)"));
const fallbackAssistant = message("assistant",'[[EMPTY1_READ D:\\\\AI\\\\fallback-match.txt]]');
messages.push(fallbackAssistant);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,9,
  "A recent real Send event must match the newest user bubble when ChatGPT decorates its rendered text.");

// Assistant content without a newly submitted user message is ignored.
messages.length=0;
context.location.href="https://chatgpt.com/c/another-conversation";
intervals[0]();
messages.push(message("assistant",'[[EMPTY1_TOOL {"action":"read","path":"D:\\\\fallback.txt"}]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,9);

// A JSON string may contain the marker terminator and nested braces.
messages.length=0;
context.location.href="https://chatgpt.com/c/json-boundary-test";
intervals[0]();
composer.innerText="Write exact marker content";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
messages.push(message("user","Write exact marker content"));
intervals[0]();
const writeCommand = {
  action:"write",
  path:"D:\\AI\\[model] output.txt",
  content:'literal close ]] plus {nested object} and quotes: "ok"'
};
const writeAssistant = message("assistant","");
messages.push(writeAssistant);
intervals[0]();
writeAssistant.innerText="[[EMPTY1_TOOL " + JSON.stringify(writeCommand) + "]]";
writeAssistant.textContent=writeAssistant.innerText;
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,10);
const extractedWrite = sent.filter(x=>x.type==="EMPTY1_TOOL")[9].command;
assert.equal(extractedWrite.path,writeCommand.path);
assert.equal(extractedWrite.content,writeCommand.content);

// Legacy paths may contain a single closing square bracket.
messages.length=0;
context.location.href="https://chatgpt.com/c/legacy-path-test";
intervals[0]();
composer.innerText="Read bracket path";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
messages.push(message("user","Read bracket path"));
intervals[0]();
messages.push(message("assistant","[[EMPTY1_READ D:\\AI\\[model].txt]]"));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,11);
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL")[10].command.path,"D:\\AI\\[model].txt");

// Multiple markers in one assistant message must be forwarded in order, not
// raced against the same ChatGPT composer.
messages.length=0;
context.location.href="https://chatgpt.com/c/queued-tools-test";
intervals[0]();
composer.innerText="Perform two local checks";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
messages.push(message("user","Perform two local checks"));
intervals[0]();
const queuedAssistant = message("assistant",
  '[[EMPTY1_TOOL {"action":"read","path":"D:\\\\first.txt"}]]\n' +
  '[[EMPTY1_TOOL {"action":"read","path":"D:\\\\second.txt"}]]');
messages.push(queuedAssistant);
intervals[0]();
const forwarded = sent.filter(x=>x.type==="EMPTY1_TOOL");
assert.equal(forwarded.length,13);
assert.equal(forwarded[11].command.path,"D:\\first.txt");
assert.equal(forwarded[12].command.path,"D:\\second.txt");

// React may replace the assistant message node while retaining the same marker.
// The same operation must not execute twice during one submitted user turn.
const rerenderedAssistant = message("assistant", queuedAssistant.innerText);
messages.push(rerenderedAssistant);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,13,
  "Replacing an assistant DOM node must not execute the same command twice.");

// Custom GPT conversations use /g/<gpt-id>/c/<conversation-id>, not /c/<id>
// directly from the homepage. The submitted first turn must survive that route.
messages.length=0;
context.location.href="https://chatgpt.com/g/g-custom123";
intervals[0]();
composer.innerText="Read a file in this custom GPT chat";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
context.location.href="https://chatgpt.com/g/g-custom123/c/custom-conversation";
const customGptUser = message("user","Read a file in this custom GPT chat");
const customGptAssistant = message("assistant",'[[EMPTY1_READ D:\\AI\\custom-gpt-route.txt]]');
messages.push(customGptUser,customGptAssistant);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,14,
  "The first submitted turn in a custom GPT conversation must survive the /g/<id> to /g/<id>/c/<id> route transition");
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL")[13].command.path,"D:\\AI\\custom-gpt-route.txt");

// A native host callback that never arrives must not wedge the command queue.
// The extension reports a timeout, ignores a late callback, and accepts later work.
messages.length=0;
context.location.href="https://chatgpt.com/c/native-message-timeout";
intervals[0]();
composer.innerText="Check host with a deliberately delayed response";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
messages.push(message("user","Check host with a deliberately delayed response"));
intervals[0]();
const timeoutAssistant = message("assistant",'[[EMPTY1_TOOL {"action":"ping"}]]');
messages.push(timeoutAssistant);
suppressNextToolResponse = true;
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,15,
  "The delayed native command should be dispatched exactly once");
const nativeDeadline = timerCallbacks.filter(t=>t.delay===15000 && !t.cleared).at(-1);
assert.ok(nativeDeadline,"A ping native-response deadline should be scheduled");
nativeDeadline.callback();
assert.ok(statusNodes[0].textContent.includes("did not retry it automatically"),
  "The missing native response must be reported without retrying the operation");
const afterTimeoutStatus = statusNodes[0].textContent;
lateNativeCallback({ok:true,content:"late response"});
assert.equal(statusNodes[0].textContent,afterTimeoutStatus,
  "A late native response must be ignored after a timeout was already reported");
messages.push(message("assistant",'[[EMPTY1_TOOL {"action":"status","jobId":"fixture"}]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,16,
  "The native-response timeout must release the command queue for later requests");

// Inline-code formatting and harmless spacing around the marker token remain valid.
messages.length=0;
context.location.href="https://chatgpt.com/c/lenient-marker-format";
intervals[0]();
composer.innerText="Accept a lightly formatted marker";
composer.textContent=composer.innerText;
listeners.click[0]({target:sendButton});
messages.push(message("user","Accept a lightly formatted marker"));
composer.innerText="";
composer.textContent="";
intervals[0]();
messages.push(message("assistant", String.fromCharCode(96) + '[[  EMPTY1_TOOL {"action":"ping"}  ]]' + String.fromCharCode(96)));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,17,
  "Inline-code markers with harmless surrounding whitespace should be accepted exactly once.");

console.log("EMPTY1 submission matching, route, JSON-boundary, lenient formatting, queued request, and deduplication tests passed.");