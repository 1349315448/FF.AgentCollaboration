namespace FF.AgentCollaboration.Domain;

// Classification selects only a relative name. ProjectScope still decides who may write it.
internal static class KnowledgeRecord
{
    internal static readonly string[] Kinds = ["record","task","handoff","experience","rules","chains","pitfalls","decisions"];

    internal static string Scope(KnowledgeWrite input)
    {
        if (input.Path != null || input.Kind != null && !Kinds.Contains(input.Kind))
            throw new WorkbenchError("请使用受支持的记录类别，不能指定路径");
        if (input.Domain is {} name && (name.Length is < 1 or > 32 || Reserved(name) || !char.IsLetterOrDigit(name[0]) ||
            name.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_'))))
            throw new WorkbenchError("模块短名为 1–32 个字母、汉字、数字、短横线或下划线，以文字或数字开头");
        if (input.Kind is not ("rules" or "chains" or "pitfalls" or "decisions")) return input.Scope ?? "topic";
        if (input.Scope is not (null or "project"))
            throw new WorkbenchError("项目常青类别只能用于 project 层级");
        return "project";
    }

    private static bool Reserved(string name) => name.ToUpperInvariant() is "CON" or "AUX" or "PRN" or "NUL" ||
        name.Length==4 && name[3] is >= '0' and <= '9' && name[..3].ToUpperInvariant() is "COM" or "LPT";

    internal static string Name(KnowledgeWrite input,string stamped)
    {
        string label=stamped[18..]; // yyyy-MM-dd-HHmmss-
        string prefix=input.Domain is null ? "" : input.Domain+"-";
        return input.Kind switch
        {
            "chains" => "chains/"+(input.Domain is null ? label : input.Domain+".md"),
            "rules" or "pitfalls" => input.Kind+"/"+prefix+label,
            "decisions" => "decisions/"+stamped[..7]+"-"+prefix+label,
            _ => stamped[..18]+(input.Kind is null or "record" ? "" : input.Kind+"-")+prefix+label
        };
    }
}
