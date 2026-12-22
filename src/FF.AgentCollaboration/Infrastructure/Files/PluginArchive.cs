using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Plugins;

namespace FF.AgentCollaboration.Infrastructure.Files;

internal sealed record PluginSkillPackage(string Name,string Description,Dictionary<string,byte[]> Files);
internal sealed record PluginPackage(PluginManifest Manifest,Dictionary<string,byte[]> Files,string[] Directories,PluginSkillPackage[] Skills);

internal static class PluginArchive
{
    internal const int UploadLimit=16*1024*1024;
    private const int ExtractLimit=32*1024*1024;
    private const int EntryLimit=500;
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);

    internal static byte[] ReadFile(string path)
    {
        TopicArchive.CheckPath(path);
        using var stream=ProjectFileBrowser.OpenVerified(path);
        long length=stream.Length;
        if(length is 0 or >UploadLimit) throw new WorkbenchError("插件 ZIP 必须非空且不超过 16 MiB");
        var bytes=new byte[checked((int)length)];
        try { stream.ReadExactly(bytes); }
        catch(EndOfStreamException) { throw new WorkbenchError("读取期间插件 ZIP 发生变化，请重试",WorkbenchFailure.Conflict); }
        if(stream.ReadByte()!=-1) throw new WorkbenchError("读取期间插件 ZIP 发生变化，请重试",WorkbenchFailure.Conflict);
        return bytes;
    }

    internal static string Digest(byte[] archive) => Convert.ToHexString(SHA256.HashData(archive));

    internal static PluginPackage Inspect(byte[] zip)
    {
        if(zip.Length is 0 or >UploadLimit) throw new WorkbenchError("插件 ZIP 必须非空且不超过 16 MiB");
        try
        {
            using var archive=new ZipArchive(new MemoryStream(zip,false),ZipArchiveMode.Read);
            if(archive.Entries.Count is 0 or >EntryLimit) throw new WorkbenchError("插件 ZIP 最多包含 500 个条目");
            var directories=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var entries=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files=new Dictionary<string,byte[]>(StringComparer.Ordinal);
            long total=0;
            foreach(var entry in archive.Entries)
            {
                bool directory=entry.FullName.EndsWith('/');
                int attributes=entry.ExternalAttributes;
                int unixType=(attributes>>16)&0xF000;
                if((attributes&(int)FileAttributes.ReparsePoint)!=0 || unixType!=0 && unixType!=(directory?0x4000:0x8000) ||
                   (attributes&(int)FileAttributes.Directory)!=0 && !directory)
                    throw new WorkbenchError("插件 ZIP 仅允许普通文件和目录");
                string path=PluginManifest.PortablePath(directory?entry.FullName[..^1]:entry.FullName);
                if(!entries.Add(path)) throw new WorkbenchError("插件 ZIP 中存在重复路径");
                if(directory) AddDirectory(path);
                for(int slash=path.IndexOf('/');slash>=0;slash=path.IndexOf('/',slash+1)) AddDirectory(path[..slash]);
                if(directory && entry.Length!=0 || entry.Length<0 || entry.Length>ExtractLimit-total)
                    throw new WorkbenchError("插件 ZIP 解压大小超过 32 MiB 或条目无效");
                if(directory) continue;
                using var stream=entry.Open();
                byte[] data=new byte[checked((int)entry.Length)];
                stream.ReadExactly(data);
                if(stream.ReadByte()!=-1) throw new WorkbenchError("插件 ZIP 条目长度不符");
                total+=data.Length;
                files.Add(path,data);
            }
            if(files.Keys.Any(directories.ContainsKey)) throw new WorkbenchError("插件 ZIP 中同一路径同时是文件和目录");
            if(!files.TryGetValue("ff-plugin.json",out byte[]? json) || json.Length>256*1024)
                throw new WorkbenchError("插件 ZIP 根目录需要 256 KiB 内的 ff-plugin.json");
            var manifest=(JsonSerializer.Deserialize<PluginManifest>(json,Json)??throw new WorkbenchError("插件清单为空")).Validate();
            var skills=manifest.Skills!.Select(skill=>ReadSkill(skill,files)).ToArray();
            if(skills.Select(s=>s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=skills.Length)
                throw new WorkbenchError("插件包含同名 Skill");
            return new(manifest,files,directories.Values.ToArray(),skills);

            void AddDirectory(string path)
            {
                if(directories.TryGetValue(path,out var prior) && prior!=path)
                    throw new WorkbenchError("插件 ZIP 目录的大小写拼写不一致");
                directories[path]=path;
            }
        }
        catch(Exception error) when(error is InvalidDataException or EndOfStreamException or JsonException or System.Text.DecoderFallbackException)
        { throw new WorkbenchError("插件 ZIP、清单或 Skill 格式无效"); }
    }

    private static PluginSkillPackage ReadSkill(PluginSkill skill,Dictionary<string,byte[]> files)
    {
        string path=PluginManifest.PortablePath(skill?.Path);
        if(!path.EndsWith(".md",StringComparison.OrdinalIgnoreCase) || !files.TryGetValue(path,out byte[]? document))
            throw new WorkbenchError("插件 Skill 必须指向包内 Markdown");
        var (name,description)=SkillMarkdown.Parse(SkillMarkdown.Utf8.GetString(document));
        int slash=path.LastIndexOf('/');
        string folder=path[..(slash+1)];
        var package=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase) {["SKILL.md"]=document};
        if(folder.Length!=0)
            foreach(var file in files.Where(f=>f.Key!=path && f.Key.StartsWith(folder,StringComparison.Ordinal)))
            {
                string relative=file.Key[folder.Length..];
                if(relative.Split('/').Any(p=>p.StartsWith('.')) || !package.TryAdd(relative,file.Value))
                    throw new WorkbenchError("插件 Skill 目录包含保留或重复路径");
            }
        if(package.Count>SkillFiles.MaxFiles || package.Values.Sum(value=>(long)value.Length)>SkillFiles.MaxBytes)
            throw new WorkbenchError("插件 Skill 超过托管技能包限额");
        return new(name,description,package);
    }

    internal static string DataPath(string root,string id) => Path.Combine(PluginLayout.Under(root,"data"),PluginManifest.ValidateId(id));
    internal static string InstallPath(string root,string id) => Path.Combine(PluginLayout.Under(root,"installed"),PluginManifest.ValidateId(id));
    private static string Slot(string root,ManagedPlugin plugin) => Path.Combine(InstallPath(root,plugin.Manifest.Id),WorkbenchInput.Id(plugin.Package));
    internal static string PackagePath(string root,ManagedPlugin plugin) => Path.Combine(Slot(root,plugin),"package");

    internal static void Write(string root,ManagedPlugin plugin,PluginPackage package,byte[] archive)
    {
        string slot=Slot(root,plugin);
        SkillFiles.EnsureDirectory(slot);
        string destination=PackagePath(root,plugin);
        SkillFiles.EnsureDirectory(destination);
        foreach(string directory in package.Directories) SkillFiles.EnsureDirectory(Path.Combine(destination,directory));
        foreach(var (relative,data) in package.Files)
        {
            string file=Path.Combine(destination,relative);
            SkillFiles.EnsureDirectory(Path.GetDirectoryName(file)!);
            using var guard=WorkspaceDirectoryGuard.Open(Path.GetDirectoryName(file)!);
            using var output=guard.Create(file);
            output.Write(data);
        }
        using(var guard=WorkspaceDirectoryGuard.Open(slot))
        using(var output=guard.Create(Path.Combine(slot,"archive.zip"))) output.Write(archive);
        SkillFiles.EnsureDirectory(DataPath(root,plugin.Manifest.Id));
    }

    internal static byte[] Export(string root,ManagedPlugin plugin)
    {
        byte[] bytes=SkillFiles.ReadFile(Path.Combine(Slot(root,plugin),"archive.zip"),UploadLimit);
        if(!Convert.ToHexString(SHA256.HashData(bytes)).Equals(plugin.Sha256,StringComparison.Ordinal))
            throw new WorkbenchError("已安装的插件包校验失败，请重新导入",WorkbenchFailure.Conflict);
        return bytes;
    }

    internal static void VerifyInstalled(string root,ManagedPlugin plugin)
    {
        var package=Inspect(Export(root,plugin));
        foreach(var (relative,expected) in package.Files)
        {
            var path=Path.GetFullPath(Path.Combine(PackagePath(root,plugin),relative));
            TopicArchive.CheckPath(path);
            using var stream=ProjectFileBrowser.OpenVerified(path);
            if(stream.Length!=expected.Length || !SHA256.HashData(stream).AsSpan().SequenceEqual(SHA256.HashData(expected)))
                throw new WorkbenchError("插件程序已变化，请重新安装并核对权限",WorkbenchFailure.Conflict);
        }
    }

    internal static void RemoveSlot(string root,ManagedPlugin plugin) => Remove(Slot(root,plugin));

    internal static void Remove(string path)
    {
        TopicArchive.CheckPath(path);
        if(Directory.Exists(path)) Directory.Delete(path,recursive:true);
    }
}
