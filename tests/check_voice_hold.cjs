// Run only via check_voice_actions.py with the pinned loopback host.
const {chromium}=require("playwright");
const {fakeInput}=require("./voice_input.cjs");
const assert=require("node:assert/strict");
const [base,out]=process.argv.slice(2);
require("fs").mkdirSync(out,{recursive:true});
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
  for(const width of [390,320,1440])for(const theme of ["light","dark"]){
    const mobile=width<768;
    const p=await browser.newPage({viewport:{width,height:844},colorScheme:theme,hasTouch:mobile,isMobile:mobile});
    p.setDefaultTimeout(9000);
    await fakeInput(p);
    const errors=[],modes=[];
    let posts=0,commits=0,view;
    p.on("request",r=>{if(r.url().endsWith("/voice/availability"))view=r.headers()["x-ff-view"];});
    p.on("pageerror",e=>{console.error(e.stack);errors.push(e.message);});
    p.on("websocket",ws=>{
      if(!ws.url().includes("/voice/"))return;
      modes.push(new URL(ws.url()).searchParams.get("mode"));
      ws.on("framesent",f=>{if(JSON.parse(f.payload).type==="commit")commits++;});
    });
    await p.route("**/*",r=>{
      if(r.request().method()==="POST"&&r.request().url().endsWith("/chat"))posts++;
      return r.request().url().startsWith(base)?r.continue():r.abort();
    });
    const shot=name=>p.screenshot({path:out+"/"+width+"-"+theme+"-"+name+".png"});
    const field=p.locator("#group-chat-input"),ball=p.locator(".voice-command");
    const button=p.locator(".voice-toggle:visible");
    const wait=async(fn,arg)=>{
      for(let i=0;i<100;i++){if(await p.evaluate(fn,arg))return;await p.waitForTimeout(75);}
      throw Error(String(fn));
    };
    const off=async()=>{await wait(()=>window.tracks.every(t=>t.readyState==="ended"));await p.waitForTimeout(400);};
    try{
      await p.goto(base);
      await ball.waitFor();
      await button.waitFor();
      if(mobile){
        await p.getByRole("button",{name:"轻点输入，长按说话"}).waitFor();
        assert((await field.boundingBox()).height<=41);
        assert.equal(await p.locator(".mobile-navigation button svg").count(),4);
        assert(!await p.locator("#group-chat").getByLabel("表情",{exact:true}).isVisible());
      }
      await shot("idle");
      const layout=async()=>{const metrics=await p.evaluate(()=>{
        const b=document.querySelector(".voice-command"),s=document.querySelector("#group-chat .chat-compose-box .chat-send"),t=s.closest(".chat-compose-box");
        const box=b.getBoundingClientRect(),r=s.getBoundingClientRect();
        return [box.bottom,r.top,r.right,innerWidth,t.scrollWidth,t.clientWidth,
          document.elementFromPoint(box.x+box.width/2,box.y+box.height/2)?.closest("button")?.className];
      });const [bottom,top,right,w,scroll,client,hit]=metrics;
        assert(right<=w && scroll<=client+1 && hit==="voice-command",JSON.stringify(metrics));
        if(mobile)assert(bottom<=top,JSON.stringify(metrics));
        else assert(await ball.evaluate(b=>b.closest(".chat-composer-tools")!==null));
      };
      await layout();
      if(mobile){
        const cdp=await p.context().newCDPSession(p);
        let x,y;
        const touch=(type,dy=0)=>cdp.send("Input.dispatchTouchEvent",{type,
          touchPoints:["touchEnd","touchCancel"].includes(type)?[]:[{x,y:y+dy}]});
        const down=async()=>{
          const b=await button.boundingBox();x=b.x+b.width/2;y=b.y+b.height/2;
          await touch("touchStart");
        };
        await down();await touch("touchEnd");
        await wait(()=>document.activeElement.id==="group-chat-input");
        assert.equal(await button.count(),0);
        await field.fill("保留原文");
        await field.evaluate(el=>el.setSelectionRange(1,3));
        assert.equal(await p.locator("#voice-surface button").isVisible(),false);
        await layout();
        await wait(()=>document.querySelector("#group-chat-input").offsetHeight<50);
        const sample="麻烦把今天会议上讨论的优化方案整理一下发到群里大家看看没有问题的话明天上午我们再一起确认";
        const fit=width===320?10:14;
        for(const n of [fit,fit+1,fit,fit+1]){
          await field.fill("字".repeat(n));
          assert.equal(await field.evaluate(el=>el.clientWidth>.94*el.closest(".chat-compose-box").clientWidth),n>fit);
        }
        await field.fill(sample);
        const check=await field.evaluate(el=>{
          const box=el.closest(".chat-compose-box"),r=el.getBoundingClientRect();
          return [el.clientWidth/box.clientWidth,el.scrollHeight/parseFloat(getComputedStyle(el).lineHeight),
            ...[".chat-more",".chat-at",".chat-send"].map(s=>box.querySelector(s).getBoundingClientRect().top>=r.bottom)];
        });
        assert(check[0]>.94&&check[1]<=(width===390?2:3)&&check.slice(2).every(Boolean),JSON.stringify(check));
        await shot("wide");
        await field.fill(sample.repeat(6));
        assert(await field.evaluate(el=>el.scrollHeight>el.clientHeight&&el.clientHeight<=3*parseFloat(getComputedStyle(el).lineHeight)));
        await field.fill("短句");
        assert(await field.evaluate(el=>el===document.activeElement&&!el.closest("[data-wide]")));
        await field.fill("第一行\n第二行\n第三行");
        assert(await field.evaluate(el=>el.clientHeight===3*parseFloat(getComputedStyle(el).lineHeight)));
        await p.setViewportSize({width:844,height:390});
        await wait(()=>document.querySelector(".chat-composer-tools .voice-command")?.offsetWidth>0);
        assert(await field.evaluate(el=>el.clientWidth>=el.closest(".chat-compose-box").clientWidth-12));
        await p.setViewportSize({width,height:844});
        await wait(()=>document.querySelector(".voice-dock .voice-command")?.offsetWidth===43);
        assert.equal(await field.inputValue(),"第一行\n第二行\n第三行");
        await layout();
        await p.getByLabel("更多消息工具").tap();
        for(const name of ["表情","选择图片或文件","引用成员","按住续写"])
          assert(await p.getByRole("button",{name,exact:true}).isVisible(),name);
        await p.getByLabel("更多消息工具").tap();
        await field.fill("");await field.blur();
        await down();await touch("touchMove",-20);await touch("touchEnd");
        await down();await touch("touchCancel");await p.waitForTimeout(500);
        assert.equal(modes.length,0);
        await down();await p.locator(mobile?".voice-inline-status":".voice-state").filter({hasText:"听写中"}).waitFor({state:"attached"});
        assert(await ball.isDisabled());
        await p.evaluate(()=>window.framesLeft=8);
        await p.getByText("让全栈修",{exact:true}).waitFor();
        assert(await ball.isVisible());
        await touch("touchMove",-68);await p.getByText("松开取消").waitFor();
        await touch("touchEnd");await off();
        assert.equal(commits,0);
        assert.equal(await field.inputValue(),"");
        assert.equal(await p.locator(".dictation-preview").count(),0);
        await shot("cancel");
        await down();await p.locator(mobile?".voice-inline-status":".voice-state").filter({hasText:"听写中"}).waitFor({state:"attached"});
        await p.evaluate(()=>window.framesLeft=10);
        await p.getByText("让全栈修",{exact:true}).waitFor();
        assert(await p.getByText("松开填入").isVisible());
        assert.equal(await p.locator(".voice-island").count(),0);
        await shot("hold");
        await p.waitForTimeout(350);await touch("touchEnd");
      }else{
        await button.focus();await p.keyboard.down("Space");
        await p.locator(mobile?".voice-inline-status":".voice-state").filter({hasText:"听写中"}).waitFor({state:"attached"});
        await p.evaluate(()=>window.framesLeft=10);
        await p.getByText("让全栈修",{exact:true}).waitFor();
        await shot("hold");
        await p.waitForTimeout(350);await p.keyboard.up("Space");
      }
      await wait(()=>document.querySelector("#group-chat-input").value==="让全栈修登录，先别发布");
      await off();
      assert.equal(commits,1);
      if(mobile)await p.setViewportSize({width,height:466});
      await layout();
      await shot("filled");
      await ball.click();
      await p.getByText("聆听中",{exact:true}).waitFor();
      if(mobile){
        assert(await p.getByText("正在聆听",{exact:true}).isVisible());
        assert.equal(await button.count(),0);
        await p.setViewportSize({width,height:844});
      }else assert(await button.isDisabled());
      await shot("assistant");
      await p.keyboard.press("Escape");await off();
      if(theme==="light"){
        if(mobile)await p.getByLabel("更多消息工具").tap();
        await field.focus();
        await button.hover();await p.mouse.down();
        await p.locator(mobile?".voice-inline-status":".voice-state").filter({hasText:"听写中"}).waitFor({state:"attached"});
        await p.evaluate(()=>window.framesLeft=8);
        await p.getByText("让全栈修",{exact:true}).waitFor();
        await field.evaluate(el=>el.setSelectionRange(0,2));
        await off();await p.mouse.up();
        assert.equal(commits,1);
        await p.evaluate(()=>{
          const mic=navigator.mediaDevices,get=mic.getUserMedia.bind(mic);
          mic.getUserMedia=async opts=>{
            window.waiting=true;
            await new Promise(r=>window.allow=r);
            return get(opts);
          };
        });
        const before=await p.evaluate(()=>window.tracks.length);
        await button.hover();await p.mouse.down();
        await wait(()=>window.waiting);await p.mouse.up();
        await p.evaluate(()=>window.allow());
        await wait(n=>window.tracks.length>n,before);
        await off();
        assert.equal(commits,1);
        assert.equal(await field.inputValue(),"让全栈修登录，先别发布");
      }
      if(theme==="light"){
        const count=modes.length;
        for(const [assistant,typing] of [[false,true],[false,false],[true,false],[true,true]]){
          await p.evaluate(async ([view,enabled,dictationEnabled])=>{
            const url="/api/voice/settings",headers={"X-FF-View":view,"Content-Type":"application/json"};
            const saved=await (await fetch(url,{headers})).json();
            const response=await fetch(url,{method:"PUT",headers,body:JSON.stringify({...saved,enabled,dictationEnabled})});
            if(!response.ok||!(await response.json()).hasKey)throw Error("isolated settings save failed");
            document.dispatchEvent(new Event("visibilitychange"));
          },[view,assistant,typing]);
          await wait(([a,d])=>!!document.querySelector(".voice-command")===a&&!!document.querySelector(".voice-toggle")===d,[assistant,typing]);
          if(!assistant)await p.keyboard.press("Alt+Space");
          await shot(assistant?typing?"both":"assistant-only":typing?"input-only":"off");
        }
        assert.equal(count,modes.length);
      }
      assert.equal(posts,0);
      assert.deepEqual(errors,[]);
      console.log("PASS",width,theme,modes,"commits",commits);
    }catch(e){await shot("failure");throw e;}
    finally{await p.close();}
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
