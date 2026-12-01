import type { CSSProperties } from "react";
import { AGENT_AVATARS, type AvatarId } from "../../services/agentAvatars";

export function AvatarPicker({
  value,
  onChange,
  compact = false,
}: {
  value: AvatarId | "";
  onChange: (next: AvatarId | "") => void;
  compact?: boolean;
}) {
  return (
    <div className={compact ? "avatar-picker avatar-picker--compact" : "avatar-picker"} role="radiogroup" aria-label="选择角色形象">
      <button
        type="button"
        role="radio"
        aria-checked={value === ""}
        className="avatar-choice avatar-choice--auto"
        onClick={() => onChange("")}
      >
        <span className="avatar-thumb avatar-thumb--auto" aria-hidden="true">自动</span>
        <span className="avatar-choice-meta">
          <strong>自动分配</strong>
          <small>按身份匹配</small>
        </span>
      </button>
      {AGENT_AVATARS.map(item => (
        <button
          key={item.id}
          type="button"
          role="radio"
          aria-checked={value === item.id}
          className="avatar-choice"
          onClick={() => onChange(item.id)}
        >
          <span
            className="avatar-thumb"
            style={{ "--avatar-sheet": `url("${item.sprite}")`, "--avatar-accent": item.accent } as CSSProperties}
            aria-hidden="true"
          />
          <span className="avatar-choice-meta">
            <strong>{item.label}</strong>
            <small>{item.gender} · {item.tag}</small>
          </span>
        </button>
      ))}
    </div>
  );
}
