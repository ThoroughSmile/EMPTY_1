"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const source = fs.readFileSync(__dirname + "/background.js", "utf8");
let listener;
const nativeCalls = [];
const chrome = {runtime:{
  lastError:null,
  onMessage:{addListener(callback){listener=callback;}},
  sendNativeMessage(host,request,callback){nativeCalls.push({host,request,callback});}
}};
vm.runInNewContext(source,{chrome,URL});
const sender=url=>({tab:{id:1},url});
let response;
let keepOpen=listener({type:"EMPTY1_HEALTHCHECK"},sender("https://chatgpt.com/c/test"),value=>{response=value;});
assert.equal(keepOpen,true);
assert.equal(nativeCalls[0].host,"com.empty1.localreader");
assert.equal(nativeCalls[0].request.action,"ping");
nativeCalls[0].callback({ok:true,content:"ready"});
assert.equal(response.ok,true);

const request={action:"read",path:"C:\\test.txt"};
response=undefined;
keepOpen=listener({type:"EMPTY1_TOOL",command:request},sender("https://chatgpt.com/c/test"),value=>{response=value;});
assert.equal(keepOpen,true);
assert.deepEqual(nativeCalls[1].request,request);
nativeCalls[1].callback({ok:true,content:"local read succeeded"});
assert.equal(response.content,"local read succeeded");

response=undefined;
listener({type:"EMPTY1_TOOL",command:request},sender("https://example.com/"),value=>{response=value;});
assert.equal(response.ok,false);
response=undefined;
listener({type:"EMPTY1_TOOL",command:{path:"C:\\test.txt"}},sender("https://chatgpt.com/c/test"),value=>{response=value;});
assert.equal(response.ok,false);
console.log("EMPTY1 background validation and native messaging tests passed.");