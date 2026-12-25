namespace FF.AgentCollaboration.Application;

internal static class VoiceTools
{
    internal static readonly string[] Views=["chat","workstation","tiles","inspector","collab","schedules","files","kb","settings"];
    internal static string Stage(string name,VoiceRequest q)=>name switch {
        "voice_map_overview" when q.Kind=="items"=>"查文件",
        "voice_open_item"=>q.Action switch {"folder"=>"开文件夹","link"=>"开链接",_=>"开文件"},
        "voice_map_overview"=>"查项目","voice_map_agents"=>"查成员","voice_alerts"=>"查提醒",
        "voice_hangup"=>"挂断中","voice_prepare_message"=>"拟消息","voice_switch_topic"=>"切小组",
        "voice_open_view"=>q.View switch {
            "collab"=>"开协作","files"=>"开文档","kb"=>"开知识库","schedules"=>"开定时",
            "settings"=>"开设置","inspector"=>"开侧栏",_=>"切视图"},
        _=>"理解中"
    };
    private static readonly Dictionary<string,string> Fields=new() {
        ["k"]="传 items 列该组近期聊天附件和链接，默认当前组。f/l 为附件/链接引用，fd 表示能否打开所在文件夹",
        ["ref"]="仅限本次查询得到的 f 或 l，禁止传路径或网址",
        ["act"]="预览附件、打开所在文件夹（仅主电脑）、打开链接",
        ["v"]="按枚举顺序为聊天、工位、多窗口、侧栏、协作、定时任务、项目文件、知识库、设置",
        ["p"]="项目 ref，来自首屏或概览",
        ["pn"]="项目末级名称或唯一简称，优先全名，多组不猜",
        ["t"]="小组 ref，来自概览或 at",
        ["tn"]="口述新目标必传组名或简称，按所有授权组匹配，勿带旧 t/p；重名时用 pn 指定项目",
        ["c"]="继续相同查询时原样使用 c",
        ["m"]="成员 ref，来自成员地图",
        ["mn"]="口述成员全名或唯一简称，优先全名，简称须人工确认；仅用 pn/tn 消歧，勿沿用旧引用",
        ["st"]="筛选 working、waking、starting、reading、waiting、idle、sleeping（自动休眠）、offline（离线）",
        ["b"]="整理后的可发送正文，去掉口头禅和给XX发消息等前缀，保留全部真实意思、问题、限定及否定条件，最多4000字。只选人可省略",
        ["fresh"]="仅明确放弃原任务并另起时传yes，单报范围不是新任务",
        ["old"]="edit 局部替换的原词，必须逐字来自本句",
        ["op"]="undo 撤销，remove_last 删刚加一段，remove_selection 删选区，edit 将 old 换成 b（省略 b 为删除），clear 直接清空正文保留收件人，review 重新核对，hold 暂停发送，forget 清除记忆，recent 最近对象，reselect 重新选人。refine 补充范围或人名，revise 直接替换为完整新正文（保留收件人），cancel 取消拟稿，write 派任务或问话，talk 选人续说，append 补一句，replace 换收件人，choose 从候选中选，reply 仅明确回复原消息",
        ["n"]="choose 时的序号字符串，从 1 开始"
    };
    private static readonly string[] Scope=["p","pn","t","tn","fresh"];
    private static readonly Dictionary<string,(string Description,string[] Keys)> Tools=new() {
        ["voice_map_overview"]=("列授权项目或用 k=items 查群聊文件和链接。指定项目列小组（含空组），首屏 vw 视图、vs 可打开视图、at 当前、ct 计数、pc/tc/mc 项目/组/人数、w/sl/of 工作/休眠/离线。各页 i 列表、ct 总数、n 名称、v 版本、ts 采样秒。失败 er 原因、d 说明、i 候选。",[..Scope,"c","k"]),
        ["voice_map_agents"]=("按范围、状态或人查成员。o 归属 own 自有/ext 外协，nd 节点，on 在线，ac 可用动作，tk 任务，空为暂无说明。",[..Scope,"m","mn","st","c"]),
        ["voice_alerts"]=("查询待审批和异常停工。a 提醒引用，k 类型，mn 发起人。仅报告，不可执行。",[..Scope,"c"]),
        ["voice_open_item"]=("打开已查到的聊天附件、所在文件夹或网页。成功静默。",["ref","act"]),
        ["voice_open_view"]=("仅打开页面。可先按项目与小组定位，默认当前授权组。按回执判定，成功静默，未确认勿重试。",["v",..Scope]),
        ["voice_hangup"]=("结束当前语音通话并关闭麦克风。用户想结束对话、告别或挂断时必须调用此工具；未调用前严禁声称已关闭",[]),
        ["voice_switch_topic"]=("在发起页切换到指定小组。成功静默，未确认勿重试。",Scope),
        ["voice_prepare_message"]=("将任务或沟通填入群聊草稿，不能发送。先交完整b和已知范围，缺人省略mn。口述名、别名或明确职责传 mn。",[..Scope,"m","mn","b","op","n","old"])
    };

    internal static bool Supports(string name)=>Tools.ContainsKey(name);
    internal static bool Valid(string name,string raw,out VoiceRequest request)
    {
        request=new();
        if(!Tools.TryGetValue(name,out var spec))return false;
        try
        {
            var obj=System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,string>>(raw);
            if(obj==null || obj.Any(kv=>!spec.Keys.Contains(kv.Key)||string.IsNullOrWhiteSpace(kv.Value)))return false;
            request=System.Text.Json.JsonSerializer.Deserialize<VoiceRequest>(raw)!;
            if(request.Fresh is not (null or "yes"))return false;
            return name switch {
                "voice_map_overview"=>request.Kind==null || request.Kind=="items" && request.ProjectRef==null && request.ProjectName==null,
                "voice_open_item"=>request.ItemRef!=null && request.Action is "preview" or "folder" or "link",
                "voice_open_view"=>Views.Contains(request.View),
                "voice_prepare_message"=>request.Operation switch {
                    "undo" or "remove_last" or "remove_selection" or "review" or "hold" or "clear" or "forget" or "cancel" or "reselect" or "recent"=>obj.Count==1,
                    "edit"=>request.Original is {Length:>0 and <=200} && obj.Keys.All(k=>k is "op" or "old" or "b"),
                    "refine"=>request.Fresh==null && request.Ordinal==null && request.Body==null &&
                        (request.AgentName!=null||request.AgentRef!=null||request.ProjectName!=null||request.ProjectRef!=null||request.TopicName!=null||request.TopicRef!=null),
                    "revise"=>request.Body!=null && obj.Count==2,
                    "choose"=>request.Ordinal!=null && obj.Keys.All(k=>k is "op" or "n" or "b"),
                    "append"=>request.Body!=null && obj.Keys.All(k=>k is "op" or "b"),
                    "talk" or "replace"=>request.AgentName!=null||request.AgentRef!=null,
                    "reply"=>request.Body!=null && request.AgentRef==null && request.AgentName==null,
                    null or "write"=>request.Body!=null || request.AgentName!=null || request.AgentRef!=null,
                    _=>false},
                _=>true
            };
        }
        catch(System.Text.Json.JsonException){return false;}
    }
    internal static object Definitions()=>Tools.Select(pair=>new {
        name=pair.Key,description=pair.Value.Description,
        inputSchema=new {type="object",properties=pair.Value.Keys.ToDictionary(k=>k,k=>k is "v" or "act" or "k"
            ?(object)new {type="string",description=Fields[k],@enum=k=="v"?Views:k=="act"?["preview","folder","link"]:["items"]}:new {type="string",description=Fields[k]}),
            required=pair.Key=="voice_open_item"?new[]{"ref","act"}:pair.Key=="voice_open_view"?["v"]:[],additionalProperties=false}
    }).ToArray();
}
