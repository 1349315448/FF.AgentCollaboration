import { memo, useState } from "react";
import { copyText } from "../../services/clipboard";
import { toast } from "../../services/feedback";
import { ChatMarkedText, type TextMark } from "../chat/ChatMarkedText";
import { niceBounds, parseChatBlocks, type ChartSpec } from "./chatReportParser";
import "./dataReport.css";

const PALETTE = [
  "var(--accent, #2f81f7)",
  "#10b981",
  "#f59e0b",
  "#8b5cf6",
  "#f43f5e",
  "#06b6d4"
];

function fmtNumber(value: number, unit?: string): string {
  const text = new Intl.NumberFormat("zh-CN", { maximumFractionDigits: 2 }).format(value);
  return unit ? `${text} ${unit}` : text;
}

function KpiChart({ spec }: { spec: Extract<ChartSpec, { type: "kpi" }> }) {
  return <div className="data-kpi-grid" role="list">
    {spec.items.map((item, idx) => (
      <div className="data-kpi-card" key={idx} role="listitem">
        <span className="data-kpi-label">{item.label}</span>
        <strong className="data-kpi-value">{item.value}</strong>
        {item.delta && <span className="data-kpi-delta" data-tone={item.tone ?? "neutral"}>{item.delta}</span>}
      </div>
    ))}
  </div>;
}

function CartesianChart({ spec }: { spec: Extract<ChartSpec, { type: "line" | "bar" }> }) {
  const [hovered, setHovered] = useState<number | null>(null);
  const allValues = spec.series.flatMap(s => s.data.filter((v): v is number => v !== null));
  const { min, max, ticks } = niceBounds(allValues, spec.type === "bar");
  const W = 520, H = 220;
  const padL = 52, padR = 16, padT = 16, padB = 34;
  const plotW = W - padL - padR;
  const plotH = H - padT - padB;
  const count = spec.x.length;
  const yOf = (v: number) => padT + plotH - ((v - min) / (max - min || 1)) * plotH;
  const xStep = count > 1 ? plotW / (spec.type === "bar" ? count : count - 1) : plotW;
  const xOf = (i: number) => spec.type === "bar"
    ? padL + xStep * (i + 0.5)
    : count === 1 ? padL + plotW / 2 : padL + xStep * i;
  const maxLabels = Math.max(2, Math.floor(plotW / 54));
  const labelStride = Math.max(1, Math.ceil(count / maxLabels));

  return <div className="data-chart-body">
    <div className="data-chart-legend">
      {spec.series.map((s, idx) => (
        <span className="data-legend-item" key={idx}>
          <span className="data-legend-dot" style={{ background: PALETTE[idx % PALETTE.length] }} />
          <span>{s.name}</span>
        </span>
      ))}
      {hovered !== null && <span className="data-chart-hover">
        <strong>{spec.x[hovered]}</strong>
        {spec.series.map((s, idx) => s.data[hovered] !== null && (
          <span key={idx}> · {s.name}: {fmtNumber(s.data[hovered]!, spec.unit)}</span>
        ))}
      </span>}
    </div>
    <svg className="data-chart-svg" viewBox={`0 0 ${W} ${H}`} role="img" aria-label={spec.title ?? "数据图表"}
      onMouseLeave={() => setHovered(null)}>
      {ticks.map((tick, idx) => {
        const y = yOf(tick);
        return <g key={idx}>
          <line className="data-grid-line" x1={padL} y1={y} x2={W - padR} y2={y} />
          <text className="data-axis-label" x={padL - 8} y={y + 3.5} textAnchor="end">{fmtNumber(tick)}</text>
        </g>;
      })}
      {spec.x.map((label, i) => (i % labelStride === 0 || i === count - 1) && (
        <text className="data-axis-label" key={i} x={xOf(i)} y={H - 10} textAnchor="middle">
          {label.length > 10 ? label.slice(0, 9) + "…" : label}
        </text>
      ))}
      {hovered !== null && (
        <line className="data-hover-line" x1={xOf(hovered)} y1={padT} x2={xOf(hovered)} y2={padT + plotH} />
      )}
      {spec.type === "line" && spec.series.map((s, sIdx) => {
        const color = PALETTE[sIdx % PALETTE.length];
        const segments: string[] = [];
        let cur: string[] = [];
        s.data.forEach((v, i) => {
          if (v === null) {
            if (cur.length) { segments.push(cur.join(" ")); cur = []; }
          } else {
            cur.push(`${xOf(i).toFixed(1)},${yOf(v).toFixed(1)}`);
          }
        });
        if (cur.length) segments.push(cur.join(" "));
        const baseY = yOf(Math.max(min, 0));
        return <g key={sIdx}>
          {spec.series.length === 1 && segments.length === 1 && s.data.every(v => v !== null) && count > 1 && (
            <polygon fill={color} fillOpacity="0.10"
              points={`${xOf(0).toFixed(1)},${baseY.toFixed(1)} ${segments[0]} ${xOf(count - 1).toFixed(1)},${baseY.toFixed(1)}`} />
          )}
          {segments.map((pts, idx) => (
            <polyline key={idx} fill="none" stroke={color} strokeWidth="2.2" strokeLinejoin="round" strokeLinecap="round" points={pts} />
          ))}
          {s.data.map((v, i) => v !== null && (
            <circle key={i} cx={xOf(i)} cy={yOf(v)} r={hovered === i ? 4.5 : 3} fill={color} stroke="var(--surface)" strokeWidth="1.5" />
          ))}
        </g>;
      })}
      {spec.type === "bar" && (() => {
        const groupW = Math.min(xStep * 0.72, 64);
        const barW = Math.max(4, (groupW - (spec.series.length - 1) * 3) / spec.series.length);
        const zeroY = yOf(Math.max(min, Math.min(max, 0)));
        return spec.x.map((_, i) => {
          const startX = xOf(i) - groupW / 2;
          return <g key={i}>
            {spec.series.map((s, sIdx) => {
              const v = s.data[i];
              if (v === null) return null;
              const y = yOf(v);
              const top = Math.min(y, zeroY);
              const height = Math.max(1.5, Math.abs(zeroY - y));
              return <rect key={sIdx} x={startX + sIdx * (barW + 3)} y={top} width={barW} height={height} rx="2"
                fill={PALETTE[sIdx % PALETTE.length]} fillOpacity={hovered === null || hovered === i ? 0.9 : 0.45} />;
            })}
          </g>;
        });
      })()}
      {spec.x.map((_, i) => {
        const bandW = spec.type === "bar" ? xStep : Math.max(14, xStep);
        const left = xOf(i) - bandW / 2;
        return <rect key={i} x={Math.max(padL, left)} y={padT} width={bandW} height={plotH}
          fill="transparent" onMouseEnter={() => setHovered(i)} />;
      })}
    </svg>
  </div>;
}

function PieChart({ spec }: { spec: Extract<ChartSpec, { type: "pie" }> }) {
  const [hovered, setHovered] = useState<number | null>(null);
  const total = spec.items.reduce((sum, item) => sum + item.value, 0);
  const cx = 86, cy = 86, r = 68, innerR = 40;
  let angle = -Math.PI / 2;

  const slices = spec.items.map((item, idx) => {
    const ratio = item.value / total;
    const sweep = ratio * Math.PI * 2;
    const start = angle;
    const end = angle + sweep;
    angle = end;
    const largeArc = sweep > Math.PI ? 1 : 0;
    const fullCircle = ratio >= 0.9999;
    const x1 = cx + r * Math.cos(start), y1 = cy + r * Math.sin(start);
    const x2 = cx + r * Math.cos(end), y2 = cy + r * Math.sin(end);
    const ix1 = cx + innerR * Math.cos(end), iy1 = cy + innerR * Math.sin(end);
    const ix2 = cx + innerR * Math.cos(start), iy2 = cy + innerR * Math.sin(start);
    const d = fullCircle
      ? ""
      : `M ${x1.toFixed(2)} ${y1.toFixed(2)} A ${r} ${r} 0 ${largeArc} 1 ${x2.toFixed(2)} ${y2.toFixed(2)} L ${ix1.toFixed(2)} ${iy1.toFixed(2)} A ${innerR} ${innerR} 0 ${largeArc} 0 ${ix2.toFixed(2)} ${iy2.toFixed(2)} Z`;
    return { item, ratio, color: PALETTE[idx % PALETTE.length], d, fullCircle };
  });

  const active = hovered !== null ? slices[hovered] : null;
  return <div className="data-pie-layout">
    <svg className="data-pie-svg" viewBox="0 0 172 172" role="img" aria-label={spec.title ?? "占比图"}
      onMouseLeave={() => setHovered(null)}>
      {slices.map((s, idx) => s.fullCircle
        ? <circle key={idx} cx={cx} cy={cy} r={(r + innerR) / 2} fill="none" stroke={s.color} strokeWidth={r - innerR}
            onMouseEnter={() => setHovered(idx)} />
        : <path key={idx} d={s.d} fill={s.color} opacity={hovered === null || hovered === idx ? 0.92 : 0.45}
            onMouseEnter={() => setHovered(idx)} />)}
      <text className="data-pie-center-value" x={cx} y={cy - 2} textAnchor="middle">
        {active ? `${(active.ratio * 100).toFixed(1)}%` : fmtNumber(total)}
      </text>
      <text className="data-pie-center-label" x={cx} y={cy + 14} textAnchor="middle">
        {active ? (active.item.name.length > 8 ? active.item.name.slice(0, 7) + "…" : active.item.name) : (spec.unit || "总计")}
      </text>
    </svg>
    <ul className="data-pie-legend">
      {slices.map((s, idx) => (
        <li key={idx} data-active={hovered === idx || undefined}
          onMouseEnter={() => setHovered(idx)} onMouseLeave={() => setHovered(null)}>
          <span className="data-legend-dot" style={{ background: s.color }} />
          <span className="data-pie-name">{s.item.name}</span>
          <span className="data-pie-val">{fmtNumber(s.item.value, spec.unit)}</span>
          <small className="data-pie-pct">{(s.ratio * 100).toFixed(1)}%</small>
        </li>
      ))}
    </ul>
  </div>;
}

const typeLabel: Record<ChartSpec["type"], string> = { kpi: "指标汇总", line: "折线图", bar: "柱状图", pie: "占比图" };

export const DataChart = memo(function DataChart({ spec, raw }: { spec: ChartSpec; raw?: string }) {
  const [copied, setCopied] = useState(false);
  return <div className="data-report-card">
    <div className="data-report-head">
      <div className="data-report-title">
        <strong>{spec.title ?? typeLabel[spec.type]}</strong>
        <span className="data-report-badge">{typeLabel[spec.type]}</span>
      </div>
      {raw && <button type="button" className="text-button" onClick={async () => {
        try { await copyText(raw); setCopied(true); setTimeout(() => setCopied(false), 1500); }
        catch { toast("复制失败", "error"); }
      }}>{copied ? "已复制" : "复制数据"}</button>}
    </div>
    {spec.type === "kpi" ? <KpiChart spec={spec} /> : spec.type === "pie" ? <PieChart spec={spec} /> : <CartesianChart spec={spec} />}
  </div>;
});

const NUMERIC_CELL = /^[\s¥$€£+\-↑↓]*\d[\d,._]*(?:\.\d+)?(?:\s*[%万亿kKmMgGtT个条次单天小时分钟秒ms]*)?$/;

export const DataTable = memo(function DataTable({ headers, aligns, rows }: {
  headers: string[]; aligns: ("left" | "center" | "right")[]; rows: string[][];
}) {
  const [copied, setCopied] = useState(false);
  const colAligns = headers.map((_, col) => {
    if (aligns[col] && aligns[col] !== "left") return aligns[col];
    const nonEmpty = rows.map(r => r[col] ?? "").filter(Boolean);
    return nonEmpty.length > 0 && nonEmpty.every(cell => NUMERIC_CELL.test(cell)) ? "right" : "left";
  });

  function copyTsv() {
    const tsv = [headers.join("\t"), ...rows.map(r => r.join("\t"))].join("\n");
    void copyText(tsv).then(() => { setCopied(true); setTimeout(() => setCopied(false), 1500); }, () => toast("复制失败", "error"));
  }

  return <div className="data-table-card">
    <div className="data-table-toolbar">
      <span>表格 · {rows.length} 行</span>
      <button type="button" className="text-button" onClick={copyTsv}>{copied ? "已复制" : "复制表格"}</button>
    </div>
    <div className="data-table-scroll">
      <table className="data-table">
        <thead>
          <tr>{headers.map((h, i) => <th key={i} style={{ textAlign: colAligns[i] }}>{h}</th>)}</tr>
        </thead>
        <tbody>
          {rows.map((row, rIdx) => (
            <tr key={rIdx}>{headers.map((_, cIdx) => (
              <td key={cIdx} style={{ textAlign: colAligns[cIdx] }}>{row[cIdx] ?? ""}</td>
            ))}</tr>
          ))}
        </tbody>
      </table>
    </div>
  </div>;
});

export function ChatRichText({ text, marks }: { text: string; marks: TextMark[] }) {
  if (!text.includes("|") && !text.includes("```")) {
    return <ChatMarkedText text={text} marks={marks} />;
  }
  const blocks = parseChatBlocks(text);
  if (blocks.length === 1 && blocks[0].kind === "text") {
    return <ChatMarkedText text={text} marks={marks} />;
  }
  return <div className="chat-rich-blocks">
    {blocks.map((block, idx) => {
      if (block.kind === "table") {
        return <DataTable key={idx} headers={block.headers} aligns={block.aligns} rows={block.rows} />;
      }
      if (block.kind === "chart") {
        return <DataChart key={idx} spec={block.spec} raw={block.raw} />;
      }
      const end = block.start + block.text.length;
      const localMarks = marks
        .filter(m => m.start >= block.start && m.start + m.text.length <= end)
        .map(m => ({ ...m, start: m.start - block.start }));
      return <div className="chat-rich-text" key={idx}><ChatMarkedText text={block.text} marks={localMarks} /></div>;
    })}
  </div>;
}
