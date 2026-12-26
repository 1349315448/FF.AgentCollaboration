using System.Text.Json;
using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Domain;

internal static class AgentCommandInput
{
    internal static JsonObject Parse(string[] args,JsonNode schema)
    {
        JsonObject input;
        if (args is ["--json", _])
            input=JsonNode.Parse(args[1]) as JsonObject ?? throw new ArgumentException("参数须为 JSON 对象");
        else
        {
            input=new JsonObject();
            for (int i=0;i<args.Length;i+=2)
            {
                if (!args[i].StartsWith("--") || i+1==args.Length) throw new ArgumentException("需要 --字段 值");
                string key=args[i][2..];
                var type=schema["properties"]?[key]?["type"] ?? throw new ArgumentException("未知参数 "+key);
                string value=args[i+1];
                input.Add(key,type.ToString()=="string" || type is JsonArray && value is not ("true" or "false")
                    ? JsonValue.Create(value) : JsonNode.Parse(value));
            }
        }
        Validate(schema,input);
        return input;
    }

    internal static void Validate(JsonNode schema, JsonNode? value, string field = "参数")
    {
        string kind = value?.GetValueKind() switch {
            JsonValueKind.True or JsonValueKind.False => "boolean", JsonValueKind.Object => "object",
            JsonValueKind.Array => "array", JsonValueKind.String => "string", JsonValueKind.Number => "number", _ => "null"
        };
        bool matches(string type) => type == kind || type == "integer" && kind == "number" && int.TryParse(value!.ToJsonString(), out _);
        var type = schema["type"]!;
        if (!(type is JsonArray types ? types.Any(t => matches(t!.GetValue<string>())) : matches(type.GetValue<string>()))
            || schema["enum"] is JsonArray options && !options.Any(o => JsonNode.DeepEquals(o,value)))
            throw new WorkbenchError($"字段 {field} 的类型或取值无效");
        if (value is JsonObject obj)
        {
            if (schema["required"] is JsonArray required)
                foreach (var key in required)
                    if (!obj.ContainsKey((string)key!)) throw new WorkbenchError($"缺少字段 {key}");
            foreach (var entry in obj)
            {
                var rule = schema["properties"]?[entry.Key];
                if(rule==null)
                {
                    if((bool?)schema["additionalProperties"]==true) continue;
                    throw new WorkbenchError($"未知字段 {entry.Key}");
                }
                Validate(rule,entry.Value,entry.Key);
            }
        }
        if (value is JsonArray items && schema["items"] is JsonNode itemRule)
            foreach (var item in items) Validate(itemRule,item,field);
    }
}
