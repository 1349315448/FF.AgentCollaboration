namespace FF.AgentCollaboration.Application;

// 仅收录实时对话内置音色，模型和音色 ID 都按服务商的原始拼写传递。
// https://help.aliyun.com/zh/model-studio/omni-voice-list
// https://developers.openai.com/api/docs/guides/realtime-conversations
internal static class VoiceCatalog
{
    internal sealed record Choice(string Id,string Name);
    internal sealed record Group(string Provider,string[] Models,Choice[] Choices);

    private static readonly Choice[] Shared=[
        new("Katerina","卡捷琳娜"), new("Ryan","甜茶"), new("Jennifer","詹妮弗"),
        new("Sunny","四川-晴儿"), new("Dylan","北京-晓东"), new("Eric","四川-程川"),
        new("Peter","天津-李彼得"), new("Marcus","陕西-秦川"), new("Li","南京-老李"),
        new("Rocky","粤语-阿强"), new("Kiki","粤语-阿清")
    ];
    private static readonly Choice[] Modern=[
        new("Tina","甜甜"), new("Cindy","林欣宜"), new("Liora Mira","清欢"),
        new("Raymond","林川野"), new("Mia","舒然"), new("Theo Calm","予安"),
        new("Serena","苏瑶"), new("Maia","四月"), new("Evan","江晨"),
        new("Qiao","小乔妹"), new("Momo","茉兔"), new("Wil","伟伦"),
        new("Angel","台普-安琪"), new("Li Cassian","李公公"), new("Joyner","阿逗"),
        new("Gold","金爷"), new("Aiden","艾登"), new("Mione","敏儿"),
        new("Joseph Chen","闽南-阿樸伯"), new("Sohee","素熙"), new("Eliška","艾莉卡"),
        new("Alek","阿列克"), new("Arda","阿尔达"), new("Dolce","多尔切"),
        new("Lenn","莱恩"), new("Ono Anna","小野杏"), new("Sonrisa","索尼莎"),
        new("Bodega","博德加"), new("Andre","安德雷"), new("Radio Gol","拉迪奥·戈尔"),
        new("Rizky","阿力"), new("Roya","萝雅"), new("Hana","阿幸"),
        new("Jakub","雅克"), new("Griet","海娜"), new("Marina","玛丽娜"),
        new("Siiri","西芮"), new("Ingrid","林恩"), new("Sigga","海娜"),
        new("Bea","雅娜"), new("Chloe","思怡"), new("Emilien","埃米尔安"),
        ..Shared
    ];
    internal const string Qwen38="qwen3.8-omni-flash-realtime";
    internal static readonly Group[] Groups=[
        new("openai",["gpt-realtime","gpt-realtime-mini","gpt-realtime-1.5","gpt-realtime-2",
            "gpt-realtime-2.1","gpt-realtime-2.1-mini"],[
            new("marin","Marin"), new("cedar","Cedar"), new("alloy","Alloy"), new("ash","Ash"),
            new("ballad","Ballad"), new("coral","Coral"), new("echo","Echo"), new("sage","Sage"),
            new("shimmer","Shimmer"), new("verse","Verse")]),
        new("qwen",["qwen3.5-omni-flash-realtime","qwen3.5-omni-plus-realtime"],[
            ..Modern, new("Sunnybobi","知芝"), new("Harvey","厚"), new("Ethan","晨煦")]),
        new("qwen",[Qwen38],[
            ..Modern, new("Zane","泽恩"), new("Cici","绵绵"), new("longanlingxin","龙安灵心")]),
        new("qwen",["qwen3-omni-flash-realtime","qwen3-omni-flash-realtime-2025-09-15"],[
            new("Cherry","芊悦"), new("Nofish","不吃鱼"), new("Elias","墨讲师"),
            new("Jada","上海-阿珍"), new("Roy","闽南-阿杰"), new("Ethan","晨煦"), ..Shared])
    ];

    internal static bool Supports(string provider,string? model,string voice) =>
        Groups.Any(group=>group.Provider==provider && group.Models.Contains(model) &&
            group.Choices.Any(choice=>choice.Id==voice));
}
