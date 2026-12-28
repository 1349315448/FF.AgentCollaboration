// node tests/check_chat_performance.cjs <static> 40 <proof> native
const assert=require("node:assert/strict"),path=require("node:path");

module.exports=async function checkNative(page,id,proof,nextGeneration){
  const input=page.locator("#group-chat-input");
  const mode=async name=>page.locator('button[data-mode="'+name+'"]:visible').first().click();
  const pane=page.locator('[data-window="'+id+'"].pane');
  const viewport=pane.locator(".terminal-viewport");
  const wait=ms=>page.waitForTimeout(ms);
  await page.evaluate(id=>{
    window.nativeSockets=()=>sockets.filter(s=>String(s.url).includes(id));
    window.nativeSocket=()=>nativeSockets().at(-1);
    window.lastPrompt=()=>nativeSocket().sent.filter(s=>s.type==="prompt").at(-1);
    window.codec=[];
    const original=Terminal.prototype.write;
    Terminal.prototype.write=function(data,after){
      window.decoder=this;
      return original.call(this,data,()=>{
        const b=this.buffer.active;
        codec.push({cols:this.cols,rows:this.rows,dom:!!this.element,
          first:b.getLine(b.baseY)?.translateToString(true)});
        after?.();
      });
    };
    window.emitNative=(n,text,ws=nativeSocket())=>{
      const body=new TextEncoder().encode(text);
      const frame=new Uint8Array(8+body.length);
      new DataView(frame.buffer).setBigInt64(0,BigInt(n),true);
      frame.set(body,8);
      ws.receive(frame.buffer);
    };
  },id);
  await page.waitForFunction(()=>!!nativeSocket());
  await input.fill("群聊不丢稿");
  async function hiddenReplay(cols,rows){
    await page.evaluate(([cols,rows])=>{
      nativeSocket().receive(JSON.stringify({cols,rows,replayThrough:1}));
      emitNative(1,"\x1b[?2004h"+"x".repeat(cols-2)+"中\r\n› ");
    },[cols,rows]);
    await page.waitForFunction(()=>lastPrompt()?.revision===1 && lastPrompt().empty);
    const [frame,ack]=await page.evaluate(()=>[codec.at(-1),lastPrompt()]);
    assert.deepEqual(frame,{cols,rows,dom:false,first:"x".repeat(cols-2)+"中"});
    assert.equal(ack.bracketedPaste,true);
    assert.equal(await viewport.locator(".xterm").count(),0);
    console.log("PASS hidden native",cols,rows,ack.revision,ack.screen);
  }
  async function visible(key){
    await mode("tiles");
    const editor=viewport.locator(".xterm-helper-textarea");
    await editor.waitFor({state:"attached"});
    await page.waitForFunction(()=>decoder.element && nativeSocket().sent.some(s=>s.type==="resize"));
    await wait(460);
    assert.equal(await viewport.locator(".xterm").count(),1);
    assert.ok((await viewport.locator(".xterm-rows").innerText()).includes("中"));
    await viewport.locator(".xterm-screen").click();
    assert.equal(await editor.evaluate(e=>document.activeElement===e),true);
    await page.keyboard.press(key);
    await page.waitForFunction(key=>nativeSocket().sent.includes(key),key);
    assert.equal(await page.evaluate(key=>nativeSocket().sent.filter(x=>x===key).length,key),1);
    assert.equal(await input.inputValue(),"群聊不丢稿");
    console.log("PASS open, fit, rendered, focus, key once",key);
  }
  async function hide(){
    await mode("chat");
    await page.waitForFunction(id=>document.getElementById("terminal-"+id).hidden,id);
  }
  await hiddenReplay(92,26);
  await page.evaluate(()=>emitNative(2,"MSG_ID:deadbeef 接收"));
  await page.waitForFunction(()=>lastPrompt()?.revision===2 && lastPrompt().draftId==="deadbeef");
  await visible("a");
  await hide();
  await page.evaluate(()=>emitNative(3,"\r\x1b[2K› "));
  await page.waitForFunction(()=>lastPrompt()?.revision===3 && lastPrompt().empty);
  await page.evaluate(()=>nativeSocket().close());
  await page.waitForFunction(()=>nativeSockets().length===2);
  await hiddenReplay(121,31);
  await visible("b");
  await hide();nextGeneration();
  await page.waitForFunction(()=>nativeSockets().length===3);
  await hiddenReplay(73,21);
  await page.evaluate(()=>emitNative(50,"STALE",nativeSockets()[1]));
  await wait(120);
  assert.equal(await page.evaluate(()=>lastPrompt().revision),1);
  await visible("c");
  await page.evaluate(()=>emitNative(2,"\r\n"+"line\r\n".repeat(100)));
  await page.waitForFunction(()=>decoder.buffer.active.baseY>20);
  const scroll=await page.evaluate(()=>{
    const b=decoder.buffer.active;
    decoder.scrollLines(-6);
    const delta=b.baseY-b.viewportY;
    decoder.scrollToBottom();
    return [delta,b.baseY-b.viewportY];
  });
  assert.deepEqual(scroll,[6,0]);
  if(proof)await pane.screenshot({path:path.join(proof,"native.png")});
  console.log("PASS hidden live, reconnect, generation, stale frame, scroll, draft");
};
