import DocPreview from "./DocPreview";

export default function CollaborationDocuments({project,topic,revision,initial}:{
  project:string; topic?:string; revision?:string; initial:string
}) {
  return <DocPreview project={project} topic={topic} revision={revision} initial={initial}/>;
}
