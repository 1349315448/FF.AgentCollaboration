import {command,fact} from "./channel";
export const agentFocused=fact<{topic:string;path:string}>();
export const configureAgent=command<string>();
export const resetNewAgent=command<HTMLDialogElement>();
export const teamProposal=command<string>();
