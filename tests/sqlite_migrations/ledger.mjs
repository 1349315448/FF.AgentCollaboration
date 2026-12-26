import assert from "node:assert/strict";
import {apply} from "../../src/FF.AgentCollaboration/Plugins/DeepSeek/usage.mjs";

const [, , root, expected] = process.argv;
const warnings = [];
const handlers = new Map();
await apply({
  logger: {warn: message => warnings.push(message)},
  on: (event, callback) => handlers.set(event, callback),
  sessionProjections: {onChanged: callback => handlers.set("projection", callback)}
}, {root, session: "fixture"});
handlers.get("dispose")?.();
assert.deepEqual(warnings, expected === "reject" ? ["FF DSH usage unavailable"] : []);
assert.equal(handlers.has("session/event"), expected !== "reject");
assert.equal(handlers.has("projection"), expected !== "reject");
