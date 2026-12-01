const storageKey = "ff.workbench.theme";
const system = matchMedia("(prefers-color-scheme: dark)");
export type ThemePreference = "system" | "dark" | "light";

function storedPreference(): ThemePreference {
  try {
    const value = localStorage.getItem(storageKey);
    if (value === "light" || value === "dark") return value;
  } catch {}
  return "system";
}

let preference = storedPreference();
const listeners = new Set<() => void>();

function applyTheme() {
  const root = document.documentElement;
  const theme = preference === "system" ? (system.matches ? "dark" : "light") : preference;
  root.dataset.theme = theme;
  root.style.colorScheme = theme;
  document.querySelector('meta[name="theme-color"]')?.setAttribute("content", getComputedStyle(root).getPropertyValue("--shell").trim());
  listeners.forEach(listener => listener());
}

export const themePreference = () => preference;
export function subscribeTheme(listener: () => void) {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

export function setThemePreference(value: ThemePreference) {
  preference = value;
  try { localStorage.setItem(storageKey, value); } catch {}
  applyTheme();
}

system.addEventListener("change", () => { if (preference === "system") applyTheme(); });
window.addEventListener("storage", event => {
  if (event.key !== storageKey && event.key !== null) return;
  preference = storedPreference();
  applyTheme();
});
applyTheme();

const terminalColors = {
  background: "terminal", foreground: "text", cursor: "terminal-cursor", cursorAccent: "terminal",
  selectionBackground: "terminal-selection",
  black: "ansi-black", red: "ansi-red", green: "ansi-green", yellow: "ansi-yellow",
  blue: "ansi-blue", magenta: "ansi-magenta", cyan: "ansi-cyan", white: "ansi-white",
  brightBlack: "ansi-bright-black", brightRed: "ansi-bright-red", brightGreen: "ansi-bright-green",
  brightYellow: "ansi-bright-yellow", brightBlue: "ansi-bright-blue", brightMagenta: "ansi-bright-magenta",
  brightCyan: "ansi-bright-cyan", brightWhite: "ansi-bright-white"
};

export function terminalTheme(): Record<string, string> {
  const styles = getComputedStyle(document.documentElement);
  return Object.fromEntries(Object.entries(terminalColors).map(([key, token]) => [key, styles.getPropertyValue("--" + token).trim()]));
}
