export interface KnowledgeEntry {
  path: string;
  title?: string;
  scope: "project" | "topic" | "agent";
  agentId?: string;
  owner?: string;
  theme?: string;
}

export interface KnowledgeFolderNode {
  name: string;
  path: string;
  files: KnowledgeEntry[];
  folders: KnowledgeFolderNode[];
  totalCount: number;
  archived: boolean;
}

const archivedFolders = new Set(["archive", "archives", "archived", "归档", "history"]);

export function isArchivedFolder(name: string): boolean {
  return archivedFolders.has(name.toLocaleLowerCase());
}

export function mergeKnowledgeScopes(groups: KnowledgeEntry[][]): KnowledgeEntry[] {
  const seen = new Set<string>();
  const merged: KnowledgeEntry[] = [];
  for (const rows of groups) {
    for (const row of rows) {
      if (seen.has(row.path)) continue;
      seen.add(row.path);
      merged.push(row);
    }
  }
  return merged;
}

export function buildKnowledgeTree(items: KnowledgeEntry[], depth: number, prefix = ""): KnowledgeFolderNode {
  const grouped = new Map<string, KnowledgeEntry[]>();
  const files: KnowledgeEntry[] = [];
  for (const entry of items) {
    const segments = entry.path.split("/");
    if (segments.length <= depth + 1) {
      files.push(entry);
      continue;
    }
    const folder = segments[depth];
    const bucket = grouped.get(folder);
    if (bucket) bucket.push(entry);
    else grouped.set(folder, [entry]);
  }
  const folders = [...grouped.entries()]
    .map(([folder, children]) => {
      const folderPath = prefix ? `${prefix}/${folder}` : folder;
      const node = buildKnowledgeTree(children, depth + 1, folderPath);
      return { ...node, name: folder, path: folderPath, archived: isArchivedFolder(folder) };
    })
    .sort((left, right) => {
      if (left.archived !== right.archived) return left.archived ? 1 : -1;
      if (left.name === "records" && right.name !== "records") return 1;
      if (right.name === "records" && left.name !== "records") return -1;
      return left.name.localeCompare(right.name, "zh-Hans-CN");
    });
  const totalCount = files.length + folders.reduce((sum, child) => sum + child.totalCount, 0);
  return { name: "", path: prefix, files, folders, totalCount, archived: false };
}

export function defaultFolderOpen(folder: KnowledgeFolderNode, searching: boolean, recordsOnly: boolean): boolean {
  if (searching || recordsOnly) return true;
  if (folder.archived || folder.name === "records") return false;
  return true;
}
