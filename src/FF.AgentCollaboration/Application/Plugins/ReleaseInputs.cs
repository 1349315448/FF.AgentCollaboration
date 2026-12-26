using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Shared;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Application;

// The host constructs the two payloads. The caller never supplies signing bytes, a key or a command.
internal sealed class ReleaseInputs
{
    internal const string Plugin="ff-workbench-release", Server="workbench-release", Tool="release_plan";
    internal static readonly string[] Operations=["package_local","git_commit_push","sign_offline","sign_online","publish_github_release","publish_signaling_release"];
    internal readonly string Root,Version,Repo,Notes,Product;
    internal readonly string[] Steps;
    internal readonly string? Commit;
    internal readonly string Digest;
    internal readonly string[] Rids;
    internal readonly string[] Files;
    private readonly string project;
    private readonly Dictionary<string,string> inputs=new();
    private readonly bool package;
    internal static string Sha(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    internal static WorkbenchError Invalid()=>new("发布计划无效或输入已变化，请重新预检",WorkbenchFailure.Conflict);
    internal static string HashFile(string path)
    {
        TopicArchive.CheckPath(path);
        using var stream=ProjectFileBrowser.OpenVerified(path);
        if(stream.Length is 0 or > 536870912)throw Invalid();
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    private static string Text(JsonObject args,string key)=>args[key] is JsonValue v&&v.TryGetValue<string>(out var s)?s:"";
    internal ReleaseInputs(string projectPath,ManagedMcp server,JsonObject args)
    {
        project=projectPath;
        if(args.Any(k=>k.Value is not JsonValue val || !val.TryGetValue<string>(out _) || k.Key is not ("version" or "product" or "steps" or "notes" or "commit" or "planId")))throw Invalid();
        Version=Text(args,"version");
        Product=Text(args,"product");
        Repo=server.Env.GetValueOrDefault("RELEASE_REPO")??"";
        Notes=Text(args,"notes");
        Commit=Text(args,"commit");
        Steps=Text(args,"steps").Split(',');
        if(!Regex.IsMatch(Version,@"\A(0|[1-9][0-9]{0,8})(\.(0|[1-9][0-9]{0,8})){2,3}\z")||
           !Regex.IsMatch(Repo,@"\A[a-zA-Z0-9-]{1,39}/[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,99}\z")||
           Notes!=Notes.Trim()||Notes.Length>1000||!Regex.IsMatch(Notes,@"[\u4e00-\u9fff]")||Notes.Any(char.IsControl)||
           Product is not ("workbench" or "signaling")||!Operations.Where(Steps.Contains).SequenceEqual(Steps))throw Invalid();
        package=Steps.Contains("package_local");
        bool signaling=Product=="signaling";
        bool publish=Steps.Any(x=>x.StartsWith("publish_"));
        if(signaling&&(package||Steps.Contains("sign_offline")||Steps.Contains("publish_github_release")) ||
           !signaling&&Steps.Contains("publish_signaling_release") ||
           publish&&!Regex.IsMatch(Commit,@"\A[a-f0-9]{40}\z")||
           Steps.Contains("git_commit_push")&&publish)throw Invalid();
        Root=Path.Combine(project,"output",signaling?"signal-release":"workbench-release",Version);
        TopicArchive.CheckPath(Root);
        Rids=signaling?["linux-x64"]:(server.Env.GetValueOrDefault("PLATFORMS")??"").Split(',').Select(s=>s.Trim()).ToArray();
        if(Rids.Length!=Rids.Distinct().Count()||Rids.Except(["win-x64","linux-x64","linux-arm64"]).Any())throw Invalid();
        Files=Rids.Select(r=>Path.Combine(Root,signaling?"FF.AgentCollaboration.Signaling-linux-x64.tar.gz":
            "FF.AgentCollaboration-"+r+(r=="win-x64"?".zip":".tar.gz"))).ToArray();
        if(package)foreach(var rid in Rids)
        {
            var source=Path.Combine(project,"output",rid);
            TopicArchive.CheckPath(source);
            var options=new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint,IgnoreInaccessible=false};
            foreach(string file in Directory.EnumerateFiles(source,"*",options).Order(StringComparer.Ordinal))
            {
                string entry=Path.GetRelativePath(source,file).Replace('\\','/');
                if(inputs.Count>=4096||entry.Split('/').Any(p=>p.StartsWith('.')||p.Contains(':'))||
                   entry.Contains("..")||Regex.IsMatch(entry,@"(?i)\.(?:pfx|key|db|sqlite|pem|env)$")&&entry!="update-public.pem")throw Invalid();
                inputs.Add(rid+"/"+entry,HashFile(file));
            }
            if(!inputs.ContainsKey(rid+"/FF.AgentCollaboration"+(rid=="win-x64"?".exe":""))||
               !inputs.ContainsKey(rid+"/wwwroot/index.html")||Files.Any(File.Exists))throw Invalid();
        }
        else if(Steps.Any(s=>s!="git_commit_push"))
            foreach(var file in Files)inputs.Add(Path.GetFileName(file),HashFile(file));
        if(Steps.Contains("git_commit_push"))inputs.Add("/git",HashFile(Path.Combine(Root,"git-input.json")));
        if(publish&&!Steps.Contains("sign_online"))inputs.Add("/envelope",HashFile(Path.Combine(Root,"ff-acp-update.json")));
        Digest=Sha(JsonSerializer.SerializeToUtf8Bytes(new{project,Root,Version,Product,Steps,Repo,Notes,Commit,Rids,inputs}));
    }
    internal string GitHash=>inputs["/git"];
    internal void Pack(Action check)
    {
        Directory.CreateDirectory(Root);
        TopicArchive.CheckPath(Root);
        using var dir=WorkspaceDirectoryGuard.Open(Root);
        for(int i=0;i<Rids.Length;i++)
        {
            string rid=Rids[i],path=Files[i],tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var stream=dir.Create(tmp))
                using(var zip=rid=="win-x64"?new ZipArchive(stream,ZipArchiveMode.Create):null)
                using(var gzip=zip==null?new GZipStream(stream,CompressionLevel.Fastest):null)
                using(var tar=gzip==null?null:new System.Formats.Tar.TarWriter(gzip))
                foreach(var (key,hash) in inputs.Where(p=>p.Key.StartsWith(rid+"/",StringComparison.Ordinal)))
                {
                    string entry=key[(rid.Length+1)..];
                    string file=Path.GetFullPath(Path.Combine(project,"output",key));
                    TopicArchive.CheckPath(file);
                    using var source=ProjectFileBrowser.OpenVerified(file);
                    using var sha=SHA256.Create();
                    using var reader=new CryptoStream(source,sha,CryptoStreamMode.Read);
                    if(zip!=null)
                    {
                        using var dest=zip.CreateEntry(entry).Open();
                        reader.CopyTo(dest);
                    }
                    else
                    {
                        // Tar streams need a known length. Bound the read to one verified file.
                        if(source.Length>256*1024*1024)throw Invalid();
                        using var contents=new MemoryStream();
                        reader.CopyTo(contents);
                        contents.Position=0;
                        var item=new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile,entry){DataStream=contents};
                        if(entry=="FF.AgentCollaboration" || entry.StartsWith("plugins/",StringComparison.Ordinal)&&!entry.Contains('.'))
                            item.Mode|=UnixFileMode.UserExecute|UnixFileMode.GroupExecute|UnixFileMode.OtherExecute;
                        tar!.WriteEntry(item);
                    }
                    if(Convert.ToHexString(sha.Hash!)!=hash)throw Invalid();
                }
                var final=HashFile(tmp);
                check();
                dir.Publish(tmp,path,replace:false);
                inputs.Add(Path.GetFileName(path),final);
            }
            finally{dir.Delete(tmp);}
        }
    }
    internal void CheckFiles()
    {
        foreach(string file in Files)
            if(!inputs.TryGetValue(Path.GetFileName(file),out var expected)||HashFile(file)!=expected)throw Invalid();
    }
    internal string ManifestHash=>inputs["/envelope"];
    internal async Task Sign(bool offline,Action check)
    {
        CheckFiles();
        var assets=new JsonArray();
        for(int i=0;i<Files.Length;i++)
        {
            string name=Path.GetFileName(Files[i]);
            var row=new JsonObject{{"product",Product},{"rid",Rids[i]}};
            if(!offline)row["url"]=$"https://github.com/{Repo}/releases/download/{(Product=="signaling"?"signaling-":"")}v{Version}/{name}";
            row["sha256"]=inputs[name].ToLowerInvariant();
            assets.Add(row);
        }
        var bytes=offline?JsonSerializer.SerializeToUtf8Bytes(new{purpose="ff-offline-v1",version=Version,assets}):
            JsonSerializer.SerializeToUtf8Bytes(new{version=Version,notes=Notes,assets});
        var dir=offline?Path.Combine(Root,"offline"):Root;
        TopicArchive.CheckPath(dir);
        Directory.CreateDirectory(dir);
        var path=Path.Combine(dir,"release-input.json");
        using var guard=WorkspaceDirectoryGuard.Open(dir);
        if(!File.Exists(path))
        {
            using var f=guard.Create(path);
            f.Write(bytes);
        }
        var req=ConfirmationExecution.Validate(new("release_sign","发布计划","签署限定清单",PayloadPath:path,
            ExpectedSha256:Sha(bytes),Version:Version),project);
        check();
        var signed=await ConfirmationExecution.Execute(new("","","","",project,req,"running",null));
        if(signed.ManifestSha256==null)throw Invalid();
        if(!offline)inputs["/envelope"]=signed.ManifestSha256;
        else
        {
            string manifest=Path.Combine(dir,"ff-acp-update.json");
            using var file=ProjectFileBrowser.OpenVerified(manifest);
            if(file.Length>16383)throw Invalid();
            byte[] proof=new byte[file.Length];
            file.ReadExactly(proof);
            if(Sha(proof)!=signed.ManifestSha256)throw Invalid();
            Embed(proof,check);
        }
    }

    private void Embed(byte[] proof,Action check)
    {
        using var guard=WorkspaceDirectoryGuard.Open(Root);
        foreach(string path in Files)
        {
            string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var output=guard.Create(tmp))
                using(var source=ProjectFileBrowser.OpenVerified(path))
                {
                    if(Convert.ToHexString(SHA256.HashData(source))!=inputs[Path.GetFileName(path)])throw Invalid();
                    source.Position=0;
                    using var writer=new BinaryWriter(output);
                    if(path.EndsWith(".zip",StringComparison.Ordinal))
                    {
                        source.Position=source.Length-22;
                        using var reader=new BinaryReader(source);
                        if(reader.ReadUInt32()!=0x06054b50)throw Invalid();
                        source.Position=source.Length-2;
                        if(reader.ReadUInt16()!=0)throw Invalid();
                        source.Position=0;
                        source.CopyTo(output);
                        output.Position-=2;
                        writer.Write((ushort)(proof.Length+6));writer.Write(proof);writer.Write((ushort)proof.Length);writer.Write("FF01"u8);
                    }
                    else
                    {
                        var header=new byte[10];source.ReadExactly(header);
                        if(!header.AsSpan(0,4).SequenceEqual(new byte[]{31,139,8,0}))throw Invalid();
                        header[3]=4;writer.Write(header);writer.Write((ushort)(proof.Length+4));writer.Write("FF"u8);
                        writer.Write((ushort)proof.Length);writer.Write(proof);source.CopyTo(output);
                    }
                }
                var digest=HashFile(tmp);
                check();
                if(HashFile(path)!=inputs[Path.GetFileName(path)])throw Invalid();
                guard.Publish(tmp,path,replace:true);
                inputs[Path.GetFileName(path)]=digest;
            }
            finally{guard.Delete(tmp);}
        }
    }
}
