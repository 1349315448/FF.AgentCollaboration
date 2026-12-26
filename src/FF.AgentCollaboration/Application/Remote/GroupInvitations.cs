using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.AspNetCore.WebUtilities;

namespace FF.AgentCollaboration.Application;

internal sealed class GroupInvitations(FederationNetwork network,RtcTransport rtc,SignalingSettings signaling)
{
    internal async Task<object> Issue(WorkbenchStore db,string window,GroupShareInput input,CancellationToken ct,
        GroupInvitation? original=null,string? previousHash=null)
    {
        if (input.Connection is not ("direct" or "rtc")) throw new WorkbenchError("请选择连接方式");
        var leader=db.Window(window);
        if (original!=null && original.TopicId!=leader.TopicId)
            throw new WorkbenchError("组长已变更，请重新选择开放成员",WorkbenchFailure.Conflict);
        string purpose=string.IsNullOrWhiteSpace(input.Purpose)?"":WorkbenchInput.Text(input.Purpose,"用途",300);
        if (input.Connection=="direct" && (network.ActiveIp==null || db.FederationNode().NodeName==null))
            throw new WorkbenchError("直连暂不可用，请检查节点设置");
        if (input.Connection=="rtc" && rtc.ShareBlockReason(signaling.Read())!=null)
            throw new WorkbenchError("互联网连接暂不可用，请检查信令设置");
        string token=db.CreateGroupShare(leader.Id,input.Selection);
        try
        {
            string link;
            long? expiresAt=null;
            if (input.Connection=="rtc") (link,expiresAt)=await rtc.IssueInvitation(window,ct,token);
            else link=network.DirectShareLink(db,leader,token)??throw new WorkbenchError("直连暂不可用，请检查节点设置");
            link=QueryHelpers.AddQueryString(link,"ffGroup",db.Topic(leader.TopicId).Name);
            if (purpose.Length>0) link=QueryHelpers.AddQueryString(link,"ffPurpose",purpose);
            if (input.Selection is {MemberMode:"selected",Members.Length:1})
                link=QueryHelpers.AddQueryString(link,"ffMember",input.Selection.Members[0]);
            string id=original?.Id??Guid.NewGuid().ToString("N");
            db.SaveInvitation(new(id,window,leader.TopicId,purpose,input.Connection,input.Selection,expiresAt),token,previousHash);
            return new {id,link,expiresAt};
        }
        catch
        {
            db.DropGroupToken(token);
            throw;
        }
    }
}
