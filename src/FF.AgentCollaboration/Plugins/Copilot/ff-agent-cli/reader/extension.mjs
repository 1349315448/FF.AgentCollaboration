import {runCommand} from "./run.mjs";

// Copilot injects its SDK into approved extension processes. Keep older SDK package names compatible.
const {joinSession} = await import("@microsoft/copilot-sdk/extension").catch(error => {
  if (error.code !== "ERR_MODULE_NOT_FOUND") throw error;
  return import("@github/copilot-sdk/extension");
});
await joinSession({tools:[{
  name:"ff_agent_command",
  description:"Run FF.AgentCollaboration agent COMMAND in this pane. Use --help as the command for a list. Pass command fields in input as a JSON object.",
  parameters:{type:"object", properties:{command:{type:"string"},input:{type:"object"}}, required:["command"],additionalProperties:false},
  handler:runCommand
}]});
