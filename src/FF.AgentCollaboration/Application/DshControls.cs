using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed record DshControls(string? Mode,int Steps,bool? Recall=null)
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private static string FilePath(string root,string id)=>Path.Combine(root,"dsh-controls",id+".json");
    private static readonly object Gate=new();
    internal static DshControls Read(string root,string id)
    {
        var file=FilePath(root,id);
        var stored=File.Exists(file) ? JsonSerializer.Deserialize<DshControls>(File.ReadAllText(file),Json)
            ?? throw new WorkbenchError("DSH 节流配置不可用") : new("standard",0);
        return stored with {Recall=stored.Recall??true};
    }

    internal DshControls Save(string root,string id)
    {
        using var db=new WorkbenchStore(root);
        if(db.Window(id).Engine!="dsh") throw new WorkbenchError("仅 DSH 窗口支持节流");
        lock(Gate) return Store(root,id);
    }

    private DshControls Store(string root,string id)
    {
        var previous=Read(root,id);
        DshControls value=Mode switch {
            null when Recall!=null=>previous,
            "standard"=>new(Mode,0),
            "economy"=>new(Mode,8),
            "custom" when Steps is >=1 and <=200=>this,
            _=>throw new WorkbenchError("请选择节流方式，自定义步数为 1 至 200")
        };
        value=value with {Recall=Recall??previous.Recall};
        var file=FilePath(root,id);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp=file+"."+Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp,JsonSerializer.Serialize(value,Json));
            File.Move(temp,file,true);
        }
        finally { File.Delete(temp); }
        return value;
    }
}
