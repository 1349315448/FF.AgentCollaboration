# 条件等待替代固定延时（Condition-Based Waiting）

测试里写 `sleep(500)` 或 `setTimeout(..., 100)` 是造成“本机能过、CI 偶发挂”的头号元凶。**核心原则：等你想验证的条件真正成立，不要猜它大概需要多少毫秒。**

## 常见误区与正确做法

```ts
// ❌ 靠猜时间：机器稍慢就会偶发失败，机器快了又白等
await new Promise((r) => setTimeout(r, 200));
expect(getResult()).toBeDefined();

// ✅ 条件等待：条件一满足立刻继续，超时给出清晰报错
await waitFor(() => getResult() !== undefined, "结果生成");
expect(getResult()).toBeDefined();
```

## 通用轮询辅助函数

```ts
async function waitFor<T>(
  condition: () => T | undefined | null | false,
  description: string,
  timeoutMs = 5000,
  intervalMs = 10
): Promise<T> {
  const start = Date.now();
  while (true) {
    const value = condition();
    if (value) return value;

    if (Date.now() - start > timeoutMs) {
      throw new Error(`等待超时（${timeoutMs}ms）：${description}`);
    }
    await new Promise((r) => setTimeout(r, intervalMs));
  }
}
```

常见场景可直接套用：
- **等事件**：`waitFor(() => events.find((e) => e.type === "DONE"), "DONE 事件")`
- **等状态**：`waitFor(() => state === "ready", "进入 ready 状态")`
- **等数量**：`waitFor(() => items.length >= 3, "至少收到 3 条记录")`
- **等文件**：`waitFor(() => fs.existsSync(filePath), "目标文件落盘")`

## 避免的 3 个坑

1. **在循环外缓存旧值**：每次轮询都必须重新读取最新状态。
2. **不设超时**：条件永远不成立时会把整个测试套件挂死。
3. **忙等（1ms 或 0ms 死循环）**：白白吃满 CPU，一般 10ms~50ms 轮询间隔足够。

## 什么时候才允许写固定等待

只有在测试**时间行为本身**（如防抖 debounce、节流 throttle、心跳周期、超时过期）时才用固定延时，并且满足两点：
1. 先用条件等待确认触发动作已经开始，再等待对应时间窗；
2. 写清楚注释说明为什么是这个毫秒数（例如“心跳间隔 100ms，等 250ms 验证触发 2 次”）。
