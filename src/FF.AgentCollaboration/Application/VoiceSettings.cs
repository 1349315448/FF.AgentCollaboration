using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.AspNetCore.DataProtection;

namespace FF.AgentCollaboration.Application;

internal sealed record VoiceOptions(bool Enabled=false,string Provider="openai",string? Model=null,
    string? Endpoint=null,string? WorkspaceId=null,string DefaultMode="ptt",int SilenceHangupSeconds=60,
    int MaxCallSeconds=120,decimal? MonthlyBudgetHint=null,bool AllowRemoteVoice=false,
    string[]? AllowedTopicIds=null,string? ApiKey=null,bool ClearKey=false);

internal sealed class VoiceSettings(IDataProtectionProvider protection)
{
    private readonly ProtectedJsonSetting<VoiceOptions> setting=new(protection,
        "FF.AgentCollaboration.Voice.v1","voice_settings");

    internal VoiceOptions Read(WorkbenchStore db)
    {
        var (saved,error)=setting.Read(db);
        if(error) throw new WorkbenchError("语音配置解密失败，请检查工作台保护密钥",WorkbenchFailure.Unavailable);
        return saved??new(Model:"gpt-realtime-2.1-mini",AllowedTopicIds:[]);
    }

    internal static object View(VoiceOptions value) => new {
        value.Enabled,value.Provider,value.Model,value.Endpoint,value.WorkspaceId,value.DefaultMode,
        value.SilenceHangupSeconds,value.MaxCallSeconds,value.MonthlyBudgetHint,value.AllowRemoteVoice,
        value.AllowedTopicIds,hasKey=value.ApiKey!=null,keySuffix=value.ApiKey is {Length:>=8} key?key[^4..]:null
    };

    internal void Disable(WorkbenchStore db,VoiceOptions current)=>setting.Save(db,current with {Enabled=false});

    internal VoiceOptions Save(WorkbenchStore db,VoiceOptions input)
    {
        var old=Read(db);
        if(input.Provider is not ("openai" or "qwen") || input.DefaultMode is not ("ptt" or "continuous") ||
            input.SilenceHangupSeconds is <15 or >120 || input.MaxCallSeconds is <30 or >600 ||
            input.MonthlyBudgetHint is <0 || input.ClearKey && !string.IsNullOrEmpty(input.ApiKey))
            throw new WorkbenchError("请检查服务商、通话模式、时长、预算与密钥设置");
        string? endpoint=Optional(input.Endpoint,512);
        if(endpoint!=null && (!Uri.TryCreate(endpoint,UriKind.Absolute,out var uri) ||
            uri.Scheme is not ("wss" or "https") || uri.UserInfo!="" || uri.Query!="" || uri.Fragment!=""))
            throw new WorkbenchError("请填写不含凭据、查询参数或片段的 WSS 或 HTTPS 地址");
        string model=Optional(input.Model,128)??(input.Provider=="qwen"?"qwen3.5-omni-flash-realtime":"gpt-realtime-2.1-mini");
        var ids=(input.AllowedTopicIds??old.AllowedTopicIds??[]).Distinct().ToArray();
        var active=db.Topics().Where(t=>t.Status=="active").Select(t=>t.Id).ToHashSet();
        if(ids.Any(id=>!active.Contains(id))) throw new WorkbenchError("可用小组已变更，请刷新后重选");
        string? key=Optional(input.ApiKey,4096);
        if(key==null && !input.ClearKey && old.ApiKey!=null)
        {
            if(old.Provider!=input.Provider || old.Endpoint!=endpoint)
                throw new WorkbenchError("更换服务商或地址时，请重新输入或清空原密钥");
            key=old.ApiKey;
        }
        var saved=input with {Endpoint=endpoint,Model=model,WorkspaceId=Optional(input.WorkspaceId,128),
            AllowedTopicIds=ids,ApiKey=key,ClearKey=false};
        setting.Save(db,saved);
        return saved;
    }

    private static string? Optional(string? text,int max)
    {
        if(string.IsNullOrWhiteSpace(text)) return null;
        if(text.Length>max || text.Any(char.IsControl)) throw new WorkbenchError("语音配置过长或包含控制字符");
        return text.Trim();
    }
}
