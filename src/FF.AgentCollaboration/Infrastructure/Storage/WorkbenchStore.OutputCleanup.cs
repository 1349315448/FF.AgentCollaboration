using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal OutputUsage OutputReferences(string project) =>
        ReadSnapshot(() => new OutputReferenceRepository(Db).OutputReferences(project));
}
