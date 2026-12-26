/// <reference lib="es2023.array" />
// Only the xterm screen features actually read by the native prompt adapters.
interface Cell {
  getChars():string;
  getWidth():number;
  getFgColor():number;
  getFgColorMode():number;
  isDim():number;
  isBold():number;
  isUnderline():number;
  isFgPalette():boolean;
  isFgRGB():boolean;
  isInverse():number;
}
interface Line {
  length:number;
  isWrapped:boolean;
  translateToString(trimRight:boolean):string;
  getCell(index:number):Cell|undefined;
}
export interface ScreenBuffer {
  baseY:number;
  cursorX:number;
  cursorY:number;
  getLine(index:number):Line|undefined;
}
export interface PromptScreen {
  cols:number;
  modes:{bracketedPasteMode:boolean};
  buffer:{active:ScreenBuffer};
}
