namespace FF.AgentCollaboration.Domain;

internal static class ToolDefinition
{
    internal static object WithStringFields(string name, string description, params string[] fields) =>
        new
        {
            name,
            description,
            inputSchema = new
            {
                type = "object",
                properties = fields.ToDictionary(field => field, _ => new { type = "string" }),
                required = fields,
                additionalProperties = false
            }
        };
}
