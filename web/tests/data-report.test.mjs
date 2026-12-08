import test from "node:test";
import assert from "node:assert/strict";
import { niceBounds, parseChartSpec, parseChatBlocks } from "../src/components/common/chatReportParser.ts";

test("parseChartSpec validates kpi, line, bar, and pie specs and rejects invalid input", () => {
  const kpi = parseChartSpec(JSON.stringify({
    type: "kpi", title: "核心指标",
    items: [{ label: "总单量", value: 128, delta: "+12%" }, { label: "失败率", value: "0.8%", delta: "-0.3%" }]
  }));
  assert.equal(kpi?.type, "kpi");
  assert.equal(kpi?.items.length, 2);
  assert.equal(kpi?.items[0].tone, "up");
  assert.equal(kpi?.items[1].tone, "down");

  const line = parseChartSpec(JSON.stringify({
    type: "line", title: "趋势", unit: "单",
    x: ["周一", "周二", "周三"], series: [{ name: "已完成", data: [10, 20, 15] }]
  }));
  assert.equal(line?.type, "line");
  assert.deepEqual(line?.series[0].data, [10, 20, 15]);

  const pie = parseChartSpec(JSON.stringify({
    type: "pie", items: [{ name: "前端", value: 40 }, { name: "后端", value: 60 }]
  }));
  assert.equal(pie?.type, "pie");
  assert.equal(pie?.items.length, 2);

  assert.equal(parseChartSpec("{bad json"), null);
  assert.equal(parseChartSpec(JSON.stringify({ type: "unknown", items: [] })), null);
  assert.equal(parseChartSpec(JSON.stringify({ type: "pie", items: [{ name: "零", value: 0 }] })), null);
});

test("parseChatBlocks splits GFM tables and valid chart blocks while preserving text offsets", () => {
  const msg = [
    "@工作台用户 以下是今日汇总：",
    "| 模块 | 完成数 | 占比 |",
    "| --- | ---: | ---: |",
    "| 前端 | 12 | 40% |",
    "| 后端 | 18 | 60% |",
    "",
    "```chart",
    '{"type":"bar","title":"模块对比","x":["前端","后端"],"series":[{"name":"完成","data":[12,18]}]}',
    "```",
    "如需明细请查看报告。"
  ].join("\n");

  const blocks = parseChatBlocks(msg);
  assert.equal(blocks.length, 4);
  assert.equal(blocks[0].kind, "text");
  assert.equal(blocks[0].start, 0);
  assert.ok(blocks[0].text.startsWith("@工作台用户"));
  assert.equal(blocks[1].kind, "table");
  assert.deepEqual(blocks[1].headers, ["模块", "完成数", "占比"]);
  assert.equal(blocks[1].rows.length, 2);
  assert.equal(blocks[2].kind, "chart");
  assert.equal(blocks[2].spec.type, "bar");
  assert.equal(blocks[3].kind, "text");
  assert.equal(msg.slice(blocks[3].start, blocks[3].start + blocks[3].text.length), blocks[3].text);
});

test("parseChatBlocks keeps plain text and invalid chart fences untouched", () => {
  const plain = "@全栈GPT 请查收任务";
  const blocks = parseChatBlocks(plain);
  assert.equal(blocks.length, 1);
  assert.equal(blocks[0].kind, "text");
  assert.equal(blocks[0].text, plain);

  const invalid = "结果：\n```chart\nnot json\n```";
  const invBlocks = parseChatBlocks(invalid);
  assert.equal(invBlocks.length, 1);
  assert.equal(invBlocks[0].kind, "text");
});

test("niceBounds produces finite ascending bounds for constant negative, positive, and zero series", () => {
  for (const series of [[-5, -5], [-0.25, -0.25], [0, 0], [5, 5], [-10, -2]]) {
    for (const forceZero of [false, true]) {
      const b = niceBounds(series, forceZero);
      assert.ok(Number.isFinite(b.min) && Number.isFinite(b.max), JSON.stringify({ series, forceZero, b }));
      assert.ok(b.max > b.min, JSON.stringify({ series, forceZero, b }));
      assert.ok(b.ticks.length >= 2 && b.ticks.every(Number.isFinite), JSON.stringify({ series, forceZero, b }));
      for (const v of series) {
        assert.ok(v >= b.min && v <= b.max, JSON.stringify({ v, b }));
      }
    }
  }
});
