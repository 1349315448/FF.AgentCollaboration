using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal string MentionShortcut() =>
        ReadSnapshot(() => new ProjectPreferenceRepository(Db).MentionShortcut());

    internal string SaveMentionShortcut(string? chord) =>
        Atomic(() => new ProjectPreferenceRepository(Db).SaveMentionShortcut(chord));

    private string? ProjectSetting() =>
        ReadSnapshot(() => new ProjectPreferenceRepository(Db).ProjectSetting());

    internal (string? Current, string[] Paths) ProjectList(IEnumerable<string>? associated = null) =>
        ReadSnapshot(() => new ProjectPreferenceRepository(Db).ProjectList(associated));

    internal string RegisteredProject(string requested) =>
        ReadSnapshot(() => new ProjectPreferenceRepository(Db).RegisteredProject(requested));

    internal void SelectProject(string project) => Atomic(() => SaveProject(project));

    internal void RemoveProject(string project) =>
        Atomic(() => new ProjectPreferenceRepository(Db).RemoveProject(project));

    private void SaveProject(string project) =>
        Atomic(() => new ProjectPreferenceRepository(Db).SaveProject(project));

    internal List<Shortcut> Shortcuts(string engine) =>
        ReadSnapshot(() => new ProjectPreferenceRepository(Db).Shortcuts(engine));

    internal List<Shortcut> ChangeShortcuts(string engine, ChangeShortcut change) =>
        Atomic(() => new ProjectPreferenceRepository(Db).ChangeShortcuts(engine, change));
}
