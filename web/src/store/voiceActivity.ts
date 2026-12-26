import {command,fact} from "./channel";

export const voiceLayoutChanged=fact();
export const voiceSettingsChanged=fact();
export const stopCurrentVoice=command();
