using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeChatLinkMembers()
    {
        var columns = Read("PRAGMA table_info(chat_group_link)", row => row.GetString(1));
        if (!columns.Contains("first_mode")) Exec("ALTER TABLE chat_group_link ADD COLUMN first_mode TEXT NOT NULL DEFAULT 'legacy'");
        if (!columns.Contains("second_mode")) Exec("ALTER TABLE chat_group_link ADD COLUMN second_mode TEXT NOT NULL DEFAULT 'legacy'");
        if (!columns.Contains("first_members"))
            Exec("ALTER TABLE chat_group_link ADD COLUMN first_members TEXT NOT NULL DEFAULT '[]'");
        if (!columns.Contains("second_members"))
            Exec("ALTER TABLE chat_group_link ADD COLUMN second_members TEXT NOT NULL DEFAULT '[]'");
    }

    internal List<GroupPair> GroupPairs() =>
        ReadSnapshot(() => new ChatLinkRepository(Db).GroupPairs());

    internal void ConfigureChatLinks(string id,ChatLinkSelection[] changes) =>
        Atomic(() => new ChatLinkRepository(Db).ConfigureChatLinks(id, changes));
}
