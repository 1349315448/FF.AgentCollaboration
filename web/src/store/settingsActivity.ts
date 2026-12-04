let active = false;
const listeners = new Set<(active: boolean) => void>();

export function settingsActive() { return active; }

export function setSettingsActive(value: boolean) {
  if (active === value) return;
  active = value;
  listeners.forEach(listener => listener(value));
}

export function subscribeSettingsActivity(listener: (active: boolean) => void) {
  listeners.add(listener);
  listener(active);
  return () => { listeners.delete(listener); };
}
