using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeManagedSkills()
    {
        Exec("""
        CREATE TABLE IF NOT EXISTS managed_skills(
          id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE UNIQUE,description TEXT NOT NULL,
          scope TEXT NOT NULL,project_path TEXT,engines TEXT NOT NULL,enabled INTEGER NOT NULL,
          revision TEXT NOT NULL,deleted INTEGER NOT NULL,package BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS skill_targets(
          skill TEXT NOT NULL,engine TEXT NOT NULL,project TEXT NOT NULL,name TEXT NOT NULL,root TEXT NOT NULL,owner TEXT NOT NULL,
          PRIMARY KEY(skill,engine,project,name,root));
        CREATE TABLE IF NOT EXISTS native_skill_removals(
          id TEXT PRIMARY KEY,path TEXT NOT NULL UNIQUE,revision TEXT NOT NULL,files TEXT NOT NULL,dirs TEXT NOT NULL,moved INTEGER NOT NULL);
        """);
        var columns=Read("PRAGMA table_info(managed_skills)",row=>row.GetString(1));
        if(!columns.Contains("plugin_id")) Exec("ALTER TABLE managed_skills ADD COLUMN plugin_id TEXT");
    }

    internal string[] ProjectSkillEngines(string project) =>
        ReadSnapshot(() => new SkillRepository(Db).ProjectSkillEngines(project));

    internal void ApplySkillCleanup(Action action)=>Atomic(action);

    internal List<ManagedSkill> Skills(bool includeDeleted=false) =>
        ReadSnapshot(() => new SkillRepository(Db).Skills(includeDeleted));

    internal ManagedSkill Skill(string id) =>
        ReadSnapshot(() => new SkillRepository(Db).Skill(id));

    internal Dictionary<string,byte[]> SkillPackage(string id) =>
        ReadSnapshot(() => new SkillRepository(Db).SkillPackage(id));

    internal List<(SkillTarget Target,string Root,string Owner)> SkillTargets(string id) =>
        ReadSnapshot(() => new SkillRepository(Db).SkillTargets(id));

    internal void TrackSkillTarget(string id,SkillTarget t,string path) =>
        Atomic(() => new SkillRepository(Db).TrackSkillTarget(id, t, path));

    internal void SaveSkill(ManagedSkill skill,Dictionary<string,byte[]> files,string? previousRevision)
    {
        Atomic(()=>SaveSkillCore(skill,files,previousRevision));
    }

    private void SaveSkillCore(ManagedSkill skill,Dictionary<string,byte[]> files,string? previousRevision) =>
        Atomic(() => new SkillRepository(Db).SaveSkillCore(skill, files, previousRevision));

    internal void RetireSkill(string id,string revision) =>
        Atomic(() => new SkillRepository(Db).RetireSkill(id, revision));

    internal void ForgetSkillTarget(string id,string owner) =>
        Atomic(() => new SkillRepository(Db).ForgetSkillTarget(id, owner));

    internal void FinishRetiredSkill(string id) =>
        Atomic(() => new SkillRepository(Db).FinishRetiredSkill(id));

    internal List<NativeSkillRemoval> NativeSkillRemovals() =>
        ReadSnapshot(() => new SkillRepository(Db).NativeSkillRemovals());

    internal void AuthorizeNativeRemoval(NativeSkillRemoval r) =>
        Atomic(() => new SkillRepository(Db).AuthorizeNativeRemoval(r));

    internal void MovedNativeSkill(string id) =>
        Atomic(() => new SkillRepository(Db).MovedNativeSkill(id));

    internal void FinishNativeRemoval(string id) =>
        Atomic(() => new SkillRepository(Db).FinishNativeRemoval(id));
}
