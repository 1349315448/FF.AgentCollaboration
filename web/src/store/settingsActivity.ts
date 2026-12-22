import type { SettingsCategory } from "../components/dialogs/MobileSettings";

type Listener = (active:boolean, category:SettingsCategory|null)=>void;
let active = false;
let category:SettingsCategory|null = null;
const listeners = new Set<Listener>();

export function settingsActive() { return active; }

export function setSettingsActive(value:boolean, next:SettingsCategory|null) {
  if (active===value && category===next) return;
  active=value;
  category=next;
  listeners.forEach(listener=>listener(active,category));
}

export function subscribeSettingsActivity(listener:Listener) {
  listeners.add(listener);
  listener(active,category);
  return ()=>{ listeners.delete(listener); };
}
