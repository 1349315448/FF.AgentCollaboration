using System.Text.Json;
using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeTeamProposals()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS team_proposals(
                id TEXT PRIMARY KEY, topic_id TEXT NOT NULL, leader_window_id TEXT NOT NULL,
                leader_name TEXT NOT NULL, summary TEXT NOT NULL, members TEXT NOT NULL, status TEXT NOT NULL,
                created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
            );
            CREATE UNIQUE INDEX IF NOT EXISTS team_proposals_open_topic ON team_proposals(topic_id)
                WHERE status IN ('pending','creating');
            CREATE TABLE IF NOT EXISTS team_assignments(
                window_id TEXT PRIMARY KEY, task_summary TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS team_remote_members(
                topic_id TEXT NOT NULL, remote_id TEXT NOT NULL, role TEXT NOT NULL, task_summary TEXT NOT NULL,
                PRIMARY KEY(topic_id,remote_id)
            );
            CREATE TRIGGER IF NOT EXISTS invalidate_team_proposal AFTER UPDATE OF leader_window_id,status ON topics
            WHEN OLD.leader_window_id IS NOT NEW.leader_window_id OR NEW.status='finished'
            BEGIN
                UPDATE team_proposals SET status='stale' WHERE topic_id=NEW.id AND status='pending';
            END;
            UPDATE team_proposals SET status='interrupted' WHERE status='creating';
            """);
    }

    internal List<TeamProposal> PendingTeamProposals() =>
        ReadSnapshot(() => new TeamProposalRepository(Db).PendingTeamProposals());

    internal TeamProposal TeamProposal(string topicId, string id) =>
        ReadSnapshot(() => new TeamProposalRepository(Db).TeamProposal(topicId, id));

    internal TeamProposal ProposeTeam(string grant, TeamProposalInput input) =>
        Atomic(() => new TeamProposalRepository(Db).ProposeTeam(grant, input));

    internal TeamProposal ClaimTeamProposal(string topicId, string id, Action<TeamProposal> register) =>
        Atomic(() => new TeamProposalRepository(Db).ClaimTeamProposal(topicId, id, register));

    internal void FinishTeamProposal(string topicId, string id, string status, Action<TeamProposal>? notice = null) =>
        Atomic(() => new TeamProposalRepository(Db).FinishTeamProposal(topicId, id, status, notice));

    internal void RejectTeamProposal(string topicId, string id, Action<TeamProposal>? notice = null) =>
        Atomic(() => new TeamProposalRepository(Db).RejectTeamProposal(topicId, id, notice));
}
