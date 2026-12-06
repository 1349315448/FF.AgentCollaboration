function period(text) {
  const s=String(text??"").trim().toLowerCase().replace(/[_-]+/g," ");
  if (/(?<!\d)5\s*(?:h\b|hours?\b|小时)|\bfive hours?\b/.test(s)) return "5 小时";
  if (/\bweekly\b|\bseven days?\b|(?<!\d)7\s*(?:d\b|days?\b|天)|每周|周额度/.test(s) ||
      /^(?:1\s*)?week$/.test(s)) return "每周";
  if (/monthly|\bmonth\b|每月|账单月/.test(s)) return "每月";
  return "";
}

export function quotaRows(quota,engine) {
  if (quota?.buckets?.length) return quota.buckets.map(b=>{
    const cycle=period(b.window)||period(b.name)||period(b.group);
    const label=[...new Set([b.group,b.name,b.window && (period(b.window)||b.window)].filter(Boolean))].join(" · ");
    return {label,group:b.group,cycle,percent:b.remainingPercent,amount:b.remainingAmount,unit:b.unit,reset:b.resetsAt};
  });
  return [quota?.primary,quota?.secondary].filter(Boolean).map(w=>{
    const m=w.windowDurationMins;
    const label=m===10080?"每周":m>0 && m%1440===0?m/1440+" 天":m>0 && m%60===0?m/60+" 小时":
      m>0?m+" 分钟":engine==="copilot"?"高级交互":"账户";
    return {label,cycle:period(label),percent:w.remainingPercent,reset:w.resetsAt};
  });
}

const points = /^(?:credits?|points?|积分|点数|点)$/i;
const number = new Intl.NumberFormat("zh-CN", {useGrouping:false, maximumFractionDigits:2});
const date = new Intl.DateTimeFormat("zh-CN", {year:"numeric", month:"2-digit", day:"2-digit", hour:"2-digit", minute:"2-digit", hourCycle:"h23"});
const gemini = /gemini/i;
const claude = /claude/i;
const openAi = /gpt|openai|\bo[134](?![a-z0-9])/i;

function modelRows(rows, engine, model) {
  const name = model?.trim() || (engine === "antigravity" ? "gemini" : "");
  const family = [gemini, claude, openAi].find(pattern => pattern.test(name));
  if (!family) return rows;
  const matches = rows.filter(row => row.group && family.test(row.group));
  return matches.length ? matches : rows;
}

function time(value) {
  const instant = new Date(value);
  return Number.isFinite(instant.getTime()) ? date.format(instant) : "";
}

function amountUnit(row) {
  if (points.test(row.unit) || (!row.unit && /积分/.test(row.label))) return "点";
  return row.unit || "";
}

function amountLabel(amount, unit) {
  return [String(amount), unit].filter(Boolean).join(" ");
}

function compactLimits(rows) {
  const limits = rows.filter(row => Number.isFinite(row.percent));
  if (!limits.length) return "";
  const cycles = [["5 小时","5h"],["每周","周"],["每月","月"]];
  const parts = cycles.flatMap(([cycle,label]) => {
    const values = limits.filter(row => row.cycle === cycle).map(row => row.percent);
    return values.length ? [label + " " + number.format(Math.min(...values)) + "%"] : [];
  });
  if (parts.length > 1) return parts.slice(0,2).join(" / ");
  return number.format(Math.min(...limits.map(row => row.percent))) + "%";
}

export function quotaPresentation({quota, loading, error}, engine, model) {
  const rows = quotaRows(quota, engine);
  const details = [];
  const summary = [];
  if (quota?.supported) {
    const summaryRows = modelRows(rows, engine, model);
    const limits = quota.unlimited ? "∞" : compactLimits(summaryRows);
    if (limits) summary.push(limits);
    for (const row of rows) {
      const quantities = [row.percent != null && row.percent + "%", row.amount != null && amountLabel(row.amount, amountUnit(row))].filter(Boolean);
      const reset = row.reset && time(row.reset * 1000);
      details.push(row.label + " 剩余 " + quantities.join(" · ") + (reset ? " · " + reset + " 重置" : ""));
    }
    if (quota.unlimited) details.push("订阅额度不限");
    const credit = quota.credits;
    if (credit?.unlimited) {
      summary.push("∞ 点");
      details.push("点数不限");
    } else if (credit?.balance != null && String(credit.balance).trim()) {
      const raw = String(credit.balance).trim();
      if (engine === "dsh") {
        summary.push(raw.replace(/^(¥[\d.-]+) CNY$|^(\$[\d.-]+) USD$/, (_, cny, usd) => cny || usd));
        if (!quota.message) details.push("余额 " + raw);
      } else if (Number.isFinite(Number(raw))) {
        summary.push(amountLabel(Math.trunc(Number(raw)), "点"));
        details.push("剩余点数 " + raw);
      }
    } else {
      const amounts = summaryRows.filter(row => Number.isFinite(row.amount));
      const balances = amounts.filter(row => amountUnit(row) === "点");
      // Only compare balances expressed in the same unit.
      const group = balances.length ? balances : !limits && amounts.length ? amounts.filter(row => amountUnit(row) === amountUnit(amounts[0])) : [];
      if (group.length) summary.push(amountLabel(number.format(Math.min(...group.map(row => row.amount))), amountUnit(group[0])));
    }
  }
  if (quota?.message) details.push(quota.message);
  if (error) details.push(error);
  if (!details.length) details.push(loading ? "正在读取额度…" : "暂时无法读取额度");
  const checked = quota?.checkedAt && time(quota.checkedAt);
  if (checked) details.push("查询时间 " + checked);
  const value = summary.join(" · ") || (loading ? "…" : "—");
  return {value, details:details.join("\n"), title:[...details,"点击刷新额度"].join("\n")};
}
