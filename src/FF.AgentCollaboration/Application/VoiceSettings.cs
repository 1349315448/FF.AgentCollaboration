using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.AspNetCore.DataProtection;

namespace FF.AgentCollaboration.Application;

internal record VoiceOptions(bool Enabled=false,string Provider="openai",string? Model=null,
    string? Endpoint=null,string? WorkspaceId=null,string DefaultMode="ptt",int SilenceHangupSeconds=60,
    int MaxCallSeconds=120,decimal? MonthlyBudgetHint=null,bool AllowRemoteVoice=false,
    string[]? AllowedTopicIds=null,string? ApiKey=null,bool ClearKey=false,
    string? ProfileId=null,string? ProfileName=null,string? Version=null,string? Voice=null,
    string? AddressAs=null,string? Style=null,string? Tone=null);

// The selected service stays in the original fields. Only the protected store can supply other keys.
internal sealed record VoiceStore : VoiceOptions
{
    public VoiceProfile[] Alternatives {get;init;}=[];
    internal VoiceProfile Selected=>new(ProfileId??"default",ProfileName??"默认配置",Provider,Model,
        Endpoint,WorkspaceId,ApiKey,MonthlyBudgetHint,Voice);
}

internal sealed record VoiceProfile(string Id,string Name,string Provider,string? Model,
    string? Endpoint,string? WorkspaceId,string? ApiKey,decimal? MonthlyBudgetHint,string? Voice=null)
{
    internal object View()=>new {Id,Name,Provider,Model,Voice,Endpoint,WorkspaceId,MonthlyBudgetHint,
        hasKey=ApiKey!=null,keySuffix=Suffix(ApiKey)};
    internal static string? Suffix(string? key)=>key is {Length:>=8}?key[^4..]:null;
}

internal sealed class VoiceSettings(IDataProtectionProvider protection)
{
    private readonly ProtectedJsonSetting<VoiceStore> setting=new(protection,
        "FF.AgentCollaboration.Voice.v1","voice_settings");

    internal VoiceStore Read(WorkbenchStore db)
    {
        var (saved,error)=setting.Read(db);
        if(error) throw new WorkbenchError("语音配置解密失败，请检查工作台保护密钥",WorkbenchFailure.Unavailable);
        if(saved==null)return new VoiceStore {Model="gpt-realtime-2.1-mini",AllowedTopicIds=[],Voice=""};
        // 旧版 OpenAI 固定使用 Marin。空串是用户明确选择的模型默认，不能在重启后改回 Marin。
        if(saved.Voice==null)
            return saved with {Voice=VoiceCatalog.Supports(saved.Provider,saved.Model,"marin")?"marin":""};
        return saved;
    }

    internal static object View(VoiceStore value,bool local) => new {
        value.Enabled,value.Provider,value.Model,value.Voice,voiceCatalog=VoiceCatalog.Groups,
        value.Endpoint,value.WorkspaceId,value.DefaultMode,value.AddressAs,style=value.Style??"concise",value.Tone,
        value.SilenceHangupSeconds,value.MaxCallSeconds,value.MonthlyBudgetHint,value.AllowRemoteVoice,
        value.AllowedTopicIds,hasKey=value.ApiKey!=null,keySuffix=VoiceProfile.Suffix(value.ApiKey),
        profileId=value.Selected.Id,profileName=value.Selected.Name,version=value.Version??"initial",
        profiles=local?value.Alternatives.Prepend(value.Selected).Select(p=>p.View()).ToArray():null
    };

    internal void Disable(WorkbenchStore db,VoiceStore current)=>
        setting.Save(db,current with {Enabled=false,Version=Guid.NewGuid().ToString("N")});

    internal const string KeyMismatch="更换服务商、地址或 Workspace ID 时，请重新输入或清空本配置的密钥";
    private static WorkbenchError Stale()=>new("语音配置已变更，请重新打开设置后再试",WorkbenchFailure.Conflict);

    internal VoiceStore Remove(WorkbenchStore db,string id,string version)
    {
        var old=Read(db);
        if(version!=(old.Version??"initial") || !old.Alternatives.Any(p=>p.Id==id))throw Stale();
        var saved=old with {Alternatives=old.Alternatives.Where(p=>p.Id!=id).ToArray(),
            Version=Guid.NewGuid().ToString("N")};
        setting.Save(db,saved);
        return saved;
    }

    internal VoiceStore Save(WorkbenchStore db,VoiceStore old,VoiceOptions input)
    {
        // Legacy single-profile clients may omit the version, but cannot overwrite a multi-profile setup.
        if((input.Version!=null || input.ProfileId!=null || old.Alternatives.Length!=0) &&
            input.Version!=(old.Version??"initial")) throw Stale();
        var profiles=old.Alternatives.Prepend(old.Selected).ToArray();
        var id=input.ProfileId??old.Selected.Id;
        var prior=id=="new"?null:profiles.SingleOrDefault(p=>p.Id==id)??throw Stale();
        var name=Optional(input.ProfileName,48)??prior?.Name??throw new WorkbenchError("请填写语音配置名称");
        if(profiles.Any(p=>p.Id!=id && string.Equals(p.Name,name,StringComparison.OrdinalIgnoreCase)))
            throw new WorkbenchError("已有同名语音配置，请换一个名称");
        if(input.Provider is not ("openai" or "qwen") || input.DefaultMode is not ("ptt" or "continuous") ||
            input.SilenceHangupSeconds is <15 or >120 || input.MaxCallSeconds is <30 or >600 ||
            input.MonthlyBudgetHint is <0 || input.ClearKey && !string.IsNullOrEmpty(input.ApiKey))
            throw new WorkbenchError("请检查服务商、通话模式、时长、预算与密钥设置");
        string? endpoint=Optional(input.Endpoint,512);
        if(endpoint!=null && (!Uri.TryCreate(endpoint,UriKind.Absolute,out var uri) ||
            uri.Scheme is not ("wss" or "https") || uri.UserInfo!="" || uri.Query!="" || uri.Fragment!=""))
            throw new WorkbenchError("请填写不含凭据、查询参数或片段的 WSS 或 HTTPS 地址");
        string model=Optional(input.Model,128)??(input.Provider=="qwen"?"qwen3.5-omni-flash-realtime":"gpt-realtime-2.1-mini");
        var voice=input.Voice??(prior?.Provider==input.Provider && prior.Model==model?prior.Voice:null)??"";
        if(voice!="" && !VoiceCatalog.Supports(input.Provider,model,voice))
            throw new WorkbenchError("当前模型不支持所选音色，请选择模型默认或重新选择音色");
        var ids=(input.AllowedTopicIds??old.AllowedTopicIds??[]).Distinct().ToArray();
        var active=db.Topics().Where(t=>t.Status=="active").Select(t=>t.Id).ToHashSet();
        if(ids.Any(id=>!active.Contains(id))) throw new WorkbenchError("可用小组已变更，请刷新后重选");
        string? key=Optional(input.ApiKey,4096);
        var workspace=Optional(input.WorkspaceId,128);
        if(key==null && !input.ClearKey && prior?.ApiKey!=null)
        {
            if(prior.Provider!=input.Provider || prior.Endpoint!=endpoint ||
                (input.Provider=="qwen" && prior.WorkspaceId!=workspace))
                throw new WorkbenchError(KeyMismatch);
            key=prior.ApiKey;
        }
        var style=input.Style??old.Style??"concise";
        if(style is not ("concise" or "warm" or "light"))throw new WorkbenchError("请选择有效的说话风格");
        var saved=new VoiceStore {
            AddressAs=Phrase(input.AddressAs??old.AddressAs,12),Style=style,Tone=Phrase(input.Tone??old.Tone,80),
            ProfileId=prior?.Id??Guid.NewGuid().ToString("N"),ProfileName=name,Version=Guid.NewGuid().ToString("N"),
            Provider=input.Provider,Endpoint=endpoint,Model=model,Voice=voice,WorkspaceId=workspace,ApiKey=key,
            MonthlyBudgetHint=input.MonthlyBudgetHint,Alternatives=profiles.Where(p=>p.Id!=id).ToArray(),
            Enabled=input.Enabled,AllowedTopicIds=ids,AllowRemoteVoice=input.AllowRemoteVoice,
            DefaultMode=input.DefaultMode,SilenceHangupSeconds=input.SilenceHangupSeconds,MaxCallSeconds=input.MaxCallSeconds
        };
        setting.Save(db,saved);
        return saved;
    }

    private static string? Phrase(string? value,int max)
    {
        if(value==null)return null;
        var clean=string.Concat(value.Where(c=>!char.IsControl(c) && c is not ('\u2028' or '\u2029')
            && char.GetUnicodeCategory(c)!=System.Globalization.UnicodeCategory.Format)).Trim();
        return Optional(clean,max);
    }

    private static string? Optional(string? text,int max)
    {
        if(string.IsNullOrWhiteSpace(text)) return null;
        if(text.Length>max || text.Any(char.IsControl)) throw new WorkbenchError("语音配置过长或包含控制字符");
        return text.Trim();
    }
}
