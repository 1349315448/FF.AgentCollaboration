import "./managedMcps.css";
import { lazy, Suspense } from "react";

const Mcps = lazy(()=>import("./ManagedMcps").then(module=>({default:module.ManagedMcps})));
const Skills = lazy(()=>import("./ManagedSkills").then(module=>({default:module.ManagedSkills})));

export function ResourceManager({kind}:{kind:"MCP"|"Skills"}) {
  return <Suspense fallback={<p role="status">正在打开…</p>}>
    {kind==="MCP"?<Mcps/>:<Skills/>}
  </Suspense>;
}
