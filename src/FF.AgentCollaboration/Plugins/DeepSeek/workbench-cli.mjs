import {runCommand} from "../copilot/ff-agent-cli/reader/run.mjs";

export const name = "ff-workbench-cli";
export const inject = ["tools"];

export function apply(ctx) {
  const {FF_DSH_CLI_EXE:executable, FF_DSH_CLI_DLL:dll, FF_DSH_CLI_SESSION:session} = process.env;
  if (!executable || !session) return;
  ctx.tools.register({
    name: "ff_agent_command",
    description: "Run a FF.AgentCollaboration agent command in this workbench window. Use --help to list commands. Pass command fields as an input JSON object.",
    parameters: {
      type: "object",
      properties: {
        command: {type:"string"},
        input: {type:"object",additionalProperties:true},
      },
      required: ["command"],
      additionalProperties: false,
    },
    output: {
      schema: {type:"string"},
      render: (_args,value) => [{type:"text",text:value}],
    },
    async execute(args,execution) {
      if (execution.agent?.session.id!==session ||
          !args || typeof args.command!=="string" ||
          (args.input!==undefined && (!args.input || typeof args.input!=="object" || Array.isArray(args.input))))
        throw new Error("Invalid workbench command or session");
      return runCommand(args,{executable,prefix:dll?[dll]:[],signal:execution.signal});
    },
  },{when:({agent})=>agent.session.id===session});
}
