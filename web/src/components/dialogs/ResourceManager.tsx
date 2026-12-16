import "./managedMcps.css";
import { lazy, Suspense } from "react";
import { PanelLoading } from "../common/PanelLoading";

const Mcps = lazy(()=>import("./ManagedMcps").then(module=>({default:module.ManagedMcps})));
const Skills = lazy(()=>import("./ManagedSkills").then(module=>({default:module.ManagedSkills})));

export function ResourceManager({kind}:{kind:"MCP"|"Skills"}) {
  return <Suspense fallback={<PanelLoading/>}>
    {kind==="MCP"?<Mcps/>:<Skills/>}
  </Suspense>;
}
