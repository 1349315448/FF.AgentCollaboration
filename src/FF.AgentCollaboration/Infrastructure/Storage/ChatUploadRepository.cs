using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ChatUploadRepository(StoreSession db)
{
    internal string ChatUploadsRoot => Path.Combine(db.Root,"chat-uploads");

    internal string ChatUploadDirectory(string post) => Path.Combine(ChatUploadsRoot,WorkbenchInput.Id(post));

    internal bool ChatUploadPath(string post,string path) => Guid.TryParseExact(post,"N",out _) &&
        ProjectFolders.Same(Path.GetDirectoryName(path),ChatUploadDirectory(post));

    internal string WriteChatUpload(string post,ChatUpload upload,int index,List<string> created)
    {
        return WriteUpload(ChatUploadDirectory(post),upload,index,created);
    }

    internal static string WriteUpload(string directory,ChatUpload upload,int index,List<string> created)
    {
        string name = WorkbenchInput.Text(upload.Name,"文件名",180);
        if (name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0 || name.Any(char.IsControl) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new WorkbenchError("附件文件名无效");
        StorageDirectories.CreatePrivateDirectory(directory);
        using var guard = WorkspaceDirectoryGuard.Open(directory);
        string path = Path.Combine(directory,$"{index:D2}-{name}");
        using var file = guard.Create(path);
        created.Add(path);
        upload.Content.CopyTo(file);
        return path;
    }
}
