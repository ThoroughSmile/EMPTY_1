"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const source = fs.readFileSync(__dirname + "/content.js", "utf8");
const messages = [], sent = [], intervals = [], statusNodes = [];
const body = { appendChild(node) { statusNodes.push(node); node.isConnected = true; } };
function message(role, text) {
  return { innerText:text||"", textContent:text||"", isConnected:true,
    getAttribute(name) { return name === "data-message-author-role" ? role : null; } };
}
const document = {
  body, documentElement:{}, getElementById(){return null;},
  createElement(){return {style:{},setAttribute(){},textContent:"",id:"",isConnected:true};},
  querySelector(){return null;},
  querySelectorAll(selector) {
    if (selector === "[data-message-author-role]") return messages;
    if (selector === '[data-message-author-role="user"]') return messages.filter(n=>n.getAttribute("data-message-author-role")==="user");
    if (selector === "button") return [];
    return [];
  },
  addEventListener(){}, execCommand(){return false;}
};
class FakeMutationObserver { constructor(callback){this.callback=callback;} observe(){} }
const window = {setInterval(callback){intervals.push(callback);return intervals.length;}};
const chrome = {runtime:{
  lastError:null,
  sendMessage(request,callback){
    sent.push(request);
    if(request.type==="EMPTY1_HEALTHCHECK") callback({ok:true,content:"ready"});
    else if(request.type==="EMPTY1_TOOL") callback({ok:true,content:"fixture result"});
  }
}};
const context = {window,document,chrome,location:{href:"https://chatgpt.com/c/test"},
 MutationObserver:FakeMutationObserver,console:{info(){},error(){}},
 setTimeout(){return 1;},clearTimeout(){},Date,InputEvent:class{},HTMLTextAreaElement:class{}};
messages.push(message("user","Old prompt"),message("assistant","Old marker [[EMPTY1_READ C:\\old\\one.txt]]"));
vm.runInNewContext(source,context,{filename:"content.js"});
assert.equal(intervals.length,1);
assert.equal(sent[0].type,"EMPTY1_HEALTHCHECK");
assert.equal(statusNodes.length,1);
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,0,"Existing markers must not run");

const newUser=message("user","Read the file");
messages.push(newUser);
intervals[0]();
const placeholder=message("assistant","");
messages.push(placeholder);
intervals[0]();
placeholder.innerText='[[EMPTY1_TOOL {"action":"read","path":"D:\\\\AI\\\\model_playground\\\\bot.py.txt"}]]';
placeholder.textContent=placeholder.innerText;
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,1,"New turn assistant placeholder must be scanned");
assert.equal(sent.find(x=>x.type==="EMPTY1_TOOL").command.path,"D:\\AI\\model_playground\\bot.py.txt");

messages.splice(0,0,message("user","Old lazy-loaded user"));
messages.splice(1,0,message("assistant",'[[EMPTY1_READ D:\\old\\lazy.txt]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,1,"Older messages inserted above transcript must be ignored");

messages.push(message("user","Read another file"));
messages.push(message("assistant",'[[EMPTY1_READ D:\\AI\\logs\\latest.log :: 20-40]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,2);
const second=sent.filter(x=>x.type==="EMPTY1_TOOL")[1].command;
assert.equal(second.path,"D:\\AI\\logs\\latest.log");
assert.equal(second.startLine,20);
assert.equal(second.endLine,40);

messages.push(message("assistant",'[[EMPTY1_TOOL {"action":"read","path":"D:\\\\fallback.txt"}]]'));
intervals[0]();
assert.equal(sent.filter(x=>x.type==="EMPTY1_TOOL").length,3,"Tail assistant fallback must be detected");
console.log("EMPTY1 content detection and startup diagnostics tests passed.");