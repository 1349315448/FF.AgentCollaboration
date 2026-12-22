import { useState, type Ref } from "react";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";

export function SecretValueInput({
  inputRef,
  label = "文本密钥",
  name = "value",
  required,
  disabled,
  placeholder,
  maxLength = 16384,
  revealed,
  onRevealedChange,
}: {
  inputRef?: Ref<HTMLInputElement>;
  label?: string;
  name?: string;
  required?: boolean;
  disabled?: boolean;
  placeholder?: string;
  maxLength?: number;
  revealed?: boolean;
  onRevealedChange?: (next: boolean) => void;
}) {
  const [innerRevealed, setInnerRevealed] = useState(false);
  const shown = revealed ?? innerRevealed;
  const toggle = () => {
    const next = !shown;
    if (onRevealedChange) onRevealedChange(next);
    else setInnerRevealed(next);
  };
  return (
    <label className="ui-field">
      {label}
      <div className="secret-input-wrap">
        <input
          ref={inputRef}
          type={shown ? "text" : "password"}
          name={name}
          autoComplete="new-password"
          spellCheck={false}
          maxLength={maxLength}
          required={required}
          disabled={disabled}
          placeholder={placeholder}
        />
        <button
          type="button"
          className="icon-button secret-eye-toggle"
          title={shown ? "隐藏本次输入" : "显示本次输入"}
          aria-label={shown ? "隐藏本次输入" : "显示本次输入"}
          aria-pressed={shown}
          disabled={disabled}
          onClick={toggle}
        >
          <WorkspaceIcon name={shown ? "eye" : "eyeOff"} />
        </button>
      </div>
    </label>
  );
}
