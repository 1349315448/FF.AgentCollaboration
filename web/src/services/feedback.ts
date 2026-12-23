import {pushNotice} from "../store/notifications";

interface ConfirmOptions {
  title?: string;
  confirmLabel?: string;
  danger?: boolean;
}

interface Confirmation extends ConfirmOptions {
  message: string;
  resolve: (answer: boolean) => void;
}

const confirmations: Confirmation[] = [];
let sequence=0;
const listeners = new Set<() => void>();

export function subscribeFeedback(listener: () => void) {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

function publish() { listeners.forEach(listener => listener()); }

export const currentConfirmation = () => confirmations[0];


export function confirmAction(message: string, options: ConfirmOptions = {}) {
  return new Promise<boolean>(resolve => {
    confirmations.push({...options, message, resolve});
    publish();
  });
}

export function resolveConfirmation(item: Confirmation, accepted: boolean) {
  if (currentConfirmation() !== item) return;
  confirmations.shift();
  item.resolve(accepted);
  publish();
}

export function toast(message: string, kind: "success"|"error"|"info" = "info") {
  pushNotice({id:`toast:${++sequence}`,title:message,kind});
}
