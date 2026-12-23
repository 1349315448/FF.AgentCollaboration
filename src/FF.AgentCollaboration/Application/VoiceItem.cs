using System.Text.RegularExpressions;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

// 原始链接和附件索引只保留在本次通话内。重新检索时必须仍与原消息完全一致。
internal sealed record VoiceItem(string TopicId,string Post,string? Key,string? Link,string Name,string Sender)
{
    private static readonly Regex Web=new(@"(?<![\w:/])https?://[^\s<>""`\\'«»“”，。！？；、（）【】]+",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(200));

    internal object Summary(string id,bool local)=>Link==null
        ? new {f=id,n=VoiceMap.Label(Name),k="file",mn=VoiceMap.Label(Sender),fd=local}
        : new {l=id,n=VoiceMap.Label(new Uri(Link).IdnHost),k="link",mn=VoiceMap.Label(Sender),fd=false};

    internal bool Supports(string? action,bool local)=>Link!=null?action=="link":
        action=="preview" || (local && action=="folder");

    internal static IEnumerable<VoiceItem> Recent(WorkbenchStore db,string topic)
    {
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach(var post in db.ChatHistory(topic).Reverse())
        {
            if(post.Topic!=topic || !post.CanForward || post.Receipts is {Length:>0} &&
                post.Receipts.All(r=>r.Delivery=="cancelled"))continue;
            foreach(var file in post.Attachments)
                if(!(file.ExpiresAt<=now))
                    yield return new(topic,post.Id,file.Key,null,file.Name,post.Sender);
            foreach(Match match in Web.Matches(post.Text))
            {
                var value=match.Value.TrimEnd('.',',','!',';',':');
                if(value.Length>4096)continue;
                var excess=value.Count(c=>c==')')-value.Count(c=>c=='(');
                while(excess-- > 0 && value.EndsWith(')'))value=value[..^1];
                if(Uri.TryCreate(value,UriKind.Absolute,out var url) &&
                    url.Scheme is "https" or "http" && url.UserInfo=="" && !value.Any(char.IsControl))
                    yield return new(topic,post.Id,null,value,"",post.Sender);
            }
        }
    }
}
