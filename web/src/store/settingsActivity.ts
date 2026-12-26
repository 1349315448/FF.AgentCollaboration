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

type SettingsOpener = (target?:"devices")=>void;
let opener: SettingsOpener | undefined;

export function bindSettingsOpener(open:SettingsOpener) {
  opener=open;
  return ()=>{ if (opener===open) opener=undefined; };
}

// Acceptance is synchronous. Callers needing proof of visibility still wait for the view.
export function openSettings(target?:"devices"):boolean {
  if (!opener || (target!==undefined && target!=="devices")) return false;
  opener(target);
  return true;
}
