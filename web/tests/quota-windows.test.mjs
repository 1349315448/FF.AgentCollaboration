import test from "node:test";
import assert from "node:assert/strict";
import {quotaPresentation} from "../src/runtime/quotaWindows.js";

const display = (fields, engine="codex", model) => quotaPresentation({quota:{supported:true,...fields}}, engine, model);

test("a single subscription window has no redundant label or missing companion", () => {
  const result = display({secondary:{remainingPercent:0,windowDurationMins:10080,resetsAt:1796256000}});
  assert.equal(result.value,"0%");
  assert.match(result.title,/每周 剩余 0% .*重置/);
});

test("two periods show their tightest limits, details retain every bucket", () => {
  const result = display({buckets:[
    {group:"Gemini",name:"Pro",window:"FIVE_HOUR",remainingPercent:85},
    {group:"Gemini",name:"Flash",window:"5h",remainingPercent:90},
    {group:"Gemini",name:"Weekly",remainingPercent:92,resetsAt:1796256000}
  ],checkedAt:"2026-12-03T02:00:00Z"},"antigravity");
  assert.equal(result.value,"5h 85% / 周 92%");
  for (const detail of ["Pro","Flash","90%","重置","查询时间","点击刷新"]) assert.ok(result.title.includes(detail));
  assert.equal(display({buckets:[{name:"15 小时",remainingPercent:8},{name:"biweekly",remainingPercent:0}]}).value,"0%");
});

test("subscription plus points, independent point balances and unlimited plans", () => {
  assert.equal(display({primary:{remainingPercent:85},credits:{balance:"1200"}}).value,"85% · 1200 点");
  const points = display({credits:{balance:"12.50"}});
  assert.equal(points.value,"12 点");
  assert.match(points.title,/12\.50/);
  assert.equal(display({credits:{unlimited:true}}).value,"∞ 点");
  assert.equal(display({unlimited:true}).value,"∞");
  assert.equal(display({buckets:[{name:"加购积分",remainingAmount:12.75,unit:"credits"}]},"qoder").value,"12.75 点");
});

test("Antigravity caps follow the current model, with all groups in the tooltip", () => {
  const buckets=[
    {group:"Gemini Models",name:"5h",remainingPercent:100},
    {group:"Gemini Models",name:"Weekly",remainingPercent:100},
    {group:"Claude and GPT models",name:"5h",remainingPercent:100},
    {group:"Claude and GPT models",name:"Weekly",remainingPercent:50,resetsAt:1796256000}
  ];
  for (const [model,weekly] of [[undefined,100],["Gemini 3.8 Flash",100],["claude-opus",50],["gpt-oss",50],
    ["openai/o1",50],["o3-mini",50],["o4",50]]) {
    const result=display({buckets},"antigravity",model);
    assert.equal(result.value,`5h 100% / 周 ${weekly}%`,model);
    assert.match(result.details,/Gemini Models · Weekly 剩余 100%/);
    assert.match(result.title,/Claude and GPT models · Weekly 剩余 50%.*重置/);
  }
  const unrelated=buckets.slice(2).map(bucket=>({...bucket,group:"Legacy plan"}));
  assert.equal(display({buckets:unrelated},"antigravity","gemini-flash").value,"5h 100% / 周 50%");
  assert.equal(display({buckets},"codex").value,"5h 100% / 周 50%");
});

test("DeepSeek balance retains the currency and full top-up breakdown", () => {
  const result=display({credits:{balance:"¥12.50 CNY"},message:"可用余额 ¥12.50 CNY（充值 ¥10.00，赠金 ¥2.50）"},"dsh");
  assert.equal(result.value,"¥12.50");
  assert.match(result.title,/赠金 ¥2\.50/);
  assert.equal(display({credits:{balance:"$0.00 USD"}},"dsh").value,"$0.00");
});

test("loading, stale refresh, unavailable and invalid timestamps stay distinct", () => {
  assert.equal(quotaPresentation({loading:true},"codebuddy").value,"…");
  assert.equal(quotaPresentation({loading:true,quota:{supported:true,primary:{remainingPercent:30}}},"codebuddy").value,"30%");
  const unavailable=quotaPresentation({quota:{supported:false,message:"请先登录",checkedAt:"bad"}},"antigravity");
  assert.equal(unavailable.value,"—");
  assert.match(unavailable.title,/请先登录/);
  assert.doesNotMatch(unavailable.title,/Invalid Date/);
  assert.match(quotaPresentation({error:"连接失败"},"dsh").title,/连接失败/);
});
