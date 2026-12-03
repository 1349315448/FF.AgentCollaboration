const { execFileSync } = require("node:child_process");

module.exports = function agentCommand(exe, base, grant, name, args) {
  return JSON.parse(execFileSync(exe, ["agent", name.replaceAll("_","-"), "--stdin"], {
    input:JSON.stringify(args), encoding:"utf8", timeout:30_000, windowsHide:true,
    env:{...process.env, FF_P0_WINDOW_GRANT:grant, FF_AGENT_PORT:new URL(base).port}
  }));
};
