export type ChartSpec =
  | { type: "kpi"; title?: string; items: { label: string; value: string; delta?: string; tone?: "up" | "down" | "neutral" }[] }
  | { type: "line" | "bar"; title?: string; unit?: string; x: string[]; series: { name: string; data: (number | null)[] }[] }
  | { type: "pie"; title?: string; unit?: string; items: { name: string; value: number }[] };

export type ChatBlock =
  | { kind: "text"; start: number; text: string }
  | { kind: "table"; headers: string[]; aligns: ("left" | "center" | "right")[]; rows: string[][] }
  | { kind: "chart"; spec: ChartSpec; raw: string };

const MAX_SERIES = 6;
const MAX_POINTS = 60;
const MAX_ITEMS = 12;

function str(v: unknown, max = 80): string | undefined {
  if (typeof v === "string") {
    const t = v.trim();
    return t ? t.slice(0, max) : undefined;
  }
  if (typeof v === "number" && Number.isFinite(v)) return String(v);
  return undefined;
}

function num(v: unknown): number | null {
  if (typeof v === "number" && Number.isFinite(v)) return v;
  if (typeof v === "string" && v.trim() !== "") {
    const n = Number(v.trim());
    if (Number.isFinite(n)) return n;
  }
  return null;
}

export function parseChartSpec(raw: string): ChartSpec | null {
  let obj: unknown;
  try {
    obj = JSON.parse(raw);
  } catch {
    return null;
  }
  if (!obj || typeof obj !== "object" || Array.isArray(obj)) return null;
  const rec = obj as Record<string, unknown>;
  const type = typeof rec.type === "string" ? rec.type.trim().toLowerCase() : "";
  const title = str(rec.title, 100);
  const unit = str(rec.unit, 24);

  if (type === "kpi") {
    const list = Array.isArray(rec.items) ? rec.items : Array.isArray(rec.data) ? rec.data : null;
    if (!list || !list.length) return null;
    const items: { label: string; value: string; delta?: string; tone?: "up" | "down" | "neutral" }[] = [];
    for (const entry of list.slice(0, MAX_ITEMS)) {
      if (!entry || typeof entry !== "object") continue;
      const item = entry as Record<string, unknown>;
      const label = str(item.label ?? item.name, 48);
      const value = str(item.value, 48);
      if (!label || value === undefined) continue;
      const delta = str(item.delta ?? item.change, 32);
      const rawTone = typeof item.tone === "string" ? item.tone.toLowerCase() : "";
      const tone: "up" | "down" | "neutral" | undefined =
        rawTone === "up" || rawTone === "down" || rawTone === "neutral"
          ? rawTone
          : delta?.startsWith("+") || delta?.startsWith("↑")
            ? "up"
            : delta?.startsWith("-") || delta?.startsWith("↓")
              ? "down"
              : undefined;
      items.push({ label, value, delta, tone });
    }
    return items.length ? { type: "kpi", title, items } : null;
  }

  if (type === "pie" || type === "donut") {
    const list = Array.isArray(rec.items) ? rec.items : Array.isArray(rec.data) ? rec.data : null;
    if (!list || !list.length) return null;
    const items: { name: string; value: number }[] = [];
    for (const entry of list.slice(0, MAX_ITEMS)) {
      if (!entry || typeof entry !== "object") continue;
      const item = entry as Record<string, unknown>;
      const name = str(item.name ?? item.label, 48);
      const value = num(item.value);
      if (!name || value === null || value < 0) continue;
      items.push({ name, value });
    }
    const total = items.reduce((sum, item) => sum + item.value, 0);
    return items.length && total > 0 ? { type: "pie", title, unit, items } : null;
  }

  if (type === "line" || type === "bar") {
    const rawX = Array.isArray(rec.x) ? rec.x : Array.isArray(rec.labels) ? rec.labels : null;
    const rawSeries = Array.isArray(rec.series) ? rec.series : null;
    if (!rawX || !rawX.length || !rawSeries || !rawSeries.length) return null;
    const x = rawX.slice(0, MAX_POINTS).map((item, idx) => str(item, 32) ?? String(idx + 1));
    const series: { name: string; data: (number | null)[] }[] = [];
    for (const entry of rawSeries.slice(0, MAX_SERIES)) {
      if (!entry || typeof entry !== "object") continue;
      const item = entry as Record<string, unknown>;
      const rawData = Array.isArray(item.data) ? item.data : Array.isArray(item.values) ? item.values : null;
      if (!rawData || !rawData.length) continue;
      const data = x.map((_, i) => (i < rawData.length ? num(rawData[i]) : null));
      if (!data.some(v => v !== null)) continue;
      series.push({ name: str(item.name ?? item.label, 40) ?? `系列 ${series.length + 1}`, data });
    }
    return series.length ? { type, title, unit, x, series } : null;
  }

  return null;
}

function splitTableRow(line: string): string[] {
  let trimmed = line.trim();
  if (trimmed.startsWith("|")) trimmed = trimmed.slice(1);
  if (trimmed.endsWith("|") && !trimmed.endsWith("\\|")) trimmed = trimmed.slice(0, -1);
  const cells: string[] = [];
  let cur = "";
  for (let i = 0; i < trimmed.length; i++) {
    if (trimmed[i] === "\\" && trimmed[i + 1] === "|") {
      cur += "|";
      i++;
    } else if (trimmed[i] === "|") {
      cells.push(cur.trim());
      cur = "";
    } else {
      cur += trimmed[i];
    }
  }
  cells.push(cur.trim());
  return cells;
}

function parseSeparator(line: string): ("left" | "center" | "right")[] | null {
  if (!line.includes("|") && !line.includes("-")) return null;
  const cells = splitTableRow(line);
  if (cells.length < 2) return null;
  const aligns: ("left" | "center" | "right")[] = [];
  for (const cell of cells) {
    if (!/^:?-{2,}:?$/.test(cell)) return null;
    if (cell.startsWith(":") && cell.endsWith(":")) aligns.push("center");
    else if (cell.endsWith(":")) aligns.push("right");
    else aligns.push("left");
  }
  return aligns;
}

const CHART_FENCE = /^```(?:chart|ff-chart)[ \t]*\r?\n([\s\S]*?)\r?\n```[ \t]*$/gm;

function splitTablesInSegment(segment: string, baseOffset: number): ChatBlock[] {
  if (!segment.trim()) return [];
  if (!segment.includes("|")) return [{ kind: "text", start: baseOffset, text: segment }];
  const lines = segment.split(/\r?\n/);
  const offsets: number[] = [];
  let pos = baseOffset;
  for (let i = 0; i < lines.length; i++) {
    offsets.push(pos);
    pos += lines[i].length + (segment[pos - baseOffset + lines[i].length] === "\r" ? 2 : 1);
  }

  const out: ChatBlock[] = [];
  let textStart = 0;

  function flushText(endLine: number) {
    if (endLine <= textStart) return;
    const startOffset = offsets[textStart];
    const endOffset = endLine < lines.length ? offsets[endLine] : baseOffset + segment.length;
    const raw = segment.slice(startOffset - baseOffset, endOffset - baseOffset);
    if (raw.trim()) out.push({ kind: "text", start: startOffset, text: raw });
  }

  let i = 0;
  while (i < lines.length) {
    if (i + 2 < lines.length && lines[i].includes("|")) {
      const aligns = parseSeparator(lines[i + 1]);
      if (aligns) {
        const headers = splitTableRow(lines[i]);
        if (headers.length === aligns.length) {
          const rows: string[][] = [];
          let j = i + 2;
          while (j < lines.length && lines[j].trim() !== "" && lines[j].includes("|")) {
            const cells = splitTableRow(lines[j]);
            const normalized = headers.map((_, idx) => cells[idx] ?? "");
            rows.push(normalized);
            j++;
          }
          if (rows.length > 0) {
            flushText(i);
            out.push({ kind: "table", headers, aligns, rows });
            textStart = j;
            i = j;
            continue;
          }
        }
      }
    }
    i++;
  }
  flushText(lines.length);
  return out;
}

export function niceBounds(values: number[], forceZeroMin: boolean): { min: number; max: number; ticks: number[] } {
  const finite = values.filter(Number.isFinite);
  if (!finite.length) return { min: 0, max: 1, ticks: [0, 1] };
  let min = Math.min(...finite);
  let max = Math.max(...finite);
  if (forceZeroMin) {
    min = Math.min(0, min);
    max = Math.max(0, max);
  }
  if (min === max) {
    if (min === 0) {
      max = 1;
    } else if (min > 0) {
      min = 0;
      max = max * 1.2;
    } else {
      min = min * 1.2;
      max = 0;
    }
  }
  const span = max - min;
  const rawStep = span / 4;
  const pow = 10 ** Math.floor(Math.log10(rawStep));
  const norm = rawStep / pow;
  const step = (norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 5 ? 5 : 10) * pow;
  const niceMin = Math.floor(min / step) * step;
  const niceMax = Math.ceil(max / step) * step;
  const ticks: number[] = [];
  for (let v = niceMin; v <= niceMax + step * 0.001; v += step) {
    ticks.push(Math.round(v * 1e6) / 1e6);
  }
  return { min: niceMin, max: niceMax, ticks };
}

export function parseChatBlocks(text: string): ChatBlock[] {
  if (!text.includes("|") && !text.includes("```")) {
    return [{ kind: "text", start: 0, text }];
  }

  const out: ChatBlock[] = [];
  let cursor = 0;
  CHART_FENCE.lastIndex = 0;
  let match: RegExpExecArray | null;
  while ((match = CHART_FENCE.exec(text)) !== null) {
    const spec = parseChartSpec(match[1]);
    if (!spec) continue;
    if (match.index > cursor) {
      out.push(...splitTablesInSegment(text.slice(cursor, match.index), cursor));
    }
    out.push({ kind: "chart", spec, raw: match[1].trim() });
    cursor = match.index + match[0].length;
    if (text[cursor] === "\r") cursor++;
    if (text[cursor] === "\n") cursor++;
  }
  if (cursor < text.length) {
    out.push(...splitTablesInSegment(text.slice(cursor), cursor));
  }
  return out.length ? out : [{ kind: "text", start: 0, text }];
}
