# 定时任务

先用 `list_schedules` 查本组任务。创建时发 `schedule_create` 卡，填 `title`、`summary` 和 `schedule`。在 `schedule` 填任务 `name`、本组窗口完整 ID `target`、触发类型 `kind` 和派单正文 `message`。用户在本机或已绑定的远程工作台确认后生效。

- `once` 单次使用正整数 `delaySeconds`，或带 UTC 偏移的 ISO 8601 `runAt`，两者选一。
- `interval` 填 `intervalSeconds`（至少 60 秒），可以填 `activeWindow: {start:"22:00", end:"06:00"}` 和 `maxRuns`。
- `cron` 填五段 `cron`（例如 `0 9 * * MON`），可带 `maxRuns`。时间窗口和 Cron 按工作台时区运行。

到点在群聊点名派单。用原 MSG_ID 上报 `completed` 结案。需要回传结果时，可关联原编号向 `@工作台用户` 发最终回信。上一轮未结案或目标离线时跳过。归档后暂停。群聊头部「定时任务」支持启停、立即触发和删除。

### 确认请求示例

把 `target` 换成 `list-windows --detail true` 返回的同组窗口完整 ID，再把请求对象传给 `request_user_confirmation` 或 `request-user-confirmation --stdin`。

```jsonl
{"kind":"schedule_create","title":"创建定时任务","summary":"两分钟后复查本组待办","schedule":{"kind":"once","name":"复查待办","target":"<本组窗口完整ID>","message":"核对本组待办状态。","delaySeconds":120}}
{"kind":"schedule_create","title":"创建定时任务","summary":"夜间每半小时检查状态","schedule":{"kind":"interval","name":"夜间检查","target":"<本组窗口完整ID>","message":"记录当前状态。","intervalSeconds":1800,"activeWindow":{"start":"22:00","end":"06:00"},"maxRuns":8}}
{"kind":"schedule_create","title":"创建定时任务","summary":"每周一整理小组记录","schedule":{"kind":"cron","name":"周检","target":"<本组窗口完整ID>","message":"整理本组上周记录。","cron":"0 9 * * MON","maxRuns":4}}
```
