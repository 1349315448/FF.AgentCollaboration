using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

// 在无法初始化 Windows TLS 证书的隔离环境，仅在测试中替代两工作台间的传输。
string dll = Path.GetFullPath(args[0]);
var resolver = new AssemblyDependencyResolver(dll);
var loader = AssemblyLoadContext.Default;
loader.Resolving += (_, name) => resolver.ResolveAssemblyToPath(name) is { } path ? loader.LoadFromAssemblyPath(path) : null;
loader.ResolvingUnmanagedDll += (_, name) => resolver.ResolveUnmanagedDllToPath(name) is { } path
    ? System.Runtime.InteropServices.NativeLibrary.Load(path) : IntPtr.Zero;
var assembly = loader.LoadFromAssemblyPath(dll);
const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
Type Type(string name) => assembly.GetType("FF.AgentCollaboration." + name, throwOnError: true)!;
IDisposable Store(string path) => (IDisposable)Activator.CreateInstance(
    Type("Infrastructure.Storage.WorkbenchStore"), flags, null, [path, false, null], null)!;
object? Call(object state, string method, params object?[] values) => state.GetType().GetMethod(method, flags)!.Invoke(state, values);
object? Deserialize(string type) => JsonSerializer.Deserialize(Console.In.ReadToEnd(), Type("Domain." + type), json);
object? Get(object target, string property) => target.GetType().GetProperty(property, flags)!.GetValue(target);

using var provider = Store(args[1]);
string id = args[3];
string Link(string token)
{
    var owner = Call(provider, "Window", id)!;
    var identity = Call(provider, "FederationNode")!;
    return $"ffcp://192.0.2.1:1/share/{token}?node={Get(identity, "NodeId")}&window={id}&topic={Get(owner, "TopicId")}&pin={new string('a',64)}&agent=Reviewer";
}
object? result;
switch (args[2])
{
    case "get":
    case "enable":
        if (args[2] == "enable") Call(provider, "SetShare", id, Deserialize("ShareSettings"));
        var share = ((string Token, string Permission)?)Call(provider, "Share", id);
        result = new { enabled = share != null, permissionMode = share?.Permission ?? "read_only", direct = true, rtc = false,
            dedicatedReadOnly = Call(provider, "DedicatedReader", id), link = share is { } value ? Link(value.Token) : null };
        break;
    case "create":
        var scope = Deserialize("GroupShareInput")!;
        string token = (string)Call(provider, "CreateGroupShare", id, Get(scope, "Selection"))!;
        result = new { link = Link(token) };
        break;
    case "issue":
        var spec=Deserialize("GroupInvitation")!;
        string next=(string)Call(provider,"CreateGroupShare",id,Get(spec,"Selection"))!;
        Call(provider,"SaveInvitation",spec,next,args.Length>4?args[4]:null);
        result=new {link=Link(next)};
        break;
    case "pull":
        result=Call(provider,"ReceiveGroupPull",id,Deserialize("GroupPacket"));
        break;
    case "exchange":
        result = Call(provider,"ExchangeGroup",id,args[4],args[5],"测试设备",Deserialize("GroupExchange"),false);
        break;
    case "stage-upload":
        var route=Deserialize("GroupFileRoute")!;
        void Authorize()=>Call(provider,"CheckGroupUpload",id,args[4],args[5],route);
        try { Authorize(); }
        catch(TargetInvocationException error) when(error.InnerException?.Message=="upload_disabled")
        {
            Console.Error.WriteLine("upload_disabled");
            Environment.ExitCode=2;
            return;
        }
        var saveFile=provider.GetType().GetMethod("SavePeerFile",BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(string),typeof(string),typeof(string),typeof(string),typeof(byte[]),typeof(Action)])!;
        var upload=saveFile.Invoke(provider,[id,args[5],Get(route,"Message"),"fixture.txt","upload"u8.ToArray(),(Action)Authorize])!;
        Call(provider,"StageGroupUpload",id,route,Get(upload,"UploadId"));
        result=upload;
        break;
    case "sync-agent":
        using (var requester = Store(args[4]))
        {
            var remote = Call(requester, "Remote", id, false)!;
            var node = Call(requester, "FederationNode")!;
            var claim = Get(remote,"Claim");
            object? session;
            if (Get(remote,"Share") is string secret)
            {
                var application = Activator.CreateInstance(Type("Domain.PeerApplication"),claim,Get(remote,"Purpose"));
                session = Call(provider,"ApplyPeer",secret,Get(node,"NodeId"),Get(node,"NodeName"),"127.0.0.1",application);
            }
            else session = Call(provider,"ClaimPeer",claim,Get(node,"NodeId"));
            Call(requester,"RemoteStatus",id,session,true);
            result = Get(session!,"Id");
        }
        break;
    case "sync":
        using (var requester = Store(args[4]))
        {
            var connection = Call(requester, "GroupConnection", id)!;
            var remote = Get(connection, "Transport")!;
            bool revoking = (bool)Get(connection, "Revoking")!;
            object? application = Get(connection, "Application");
            var node = Call(requester, "FederationNode")!;
            object? nodeId = Get(node, "NodeId"), name = Get(node, "NodeName");
            object? session;
            if (Get(remote,"Token") is string access)
            {
                var push = Call(requester,"PrepareGroupPush",id,Array.Empty<string>(),null)!;
                var exchange = Call(provider,"ExchangeGroup",id,access,nodeId,name,Get(push,"Exchange"),false)!;
                session = Get(exchange,"Session");
                Call(requester,"ReceiveGroupReceipts",id,Get(exchange,"Receipts"));
            }
            else if (revoking || application == null)
                session = Call(provider,"ClaimGroupCollaboration",id,Get(remote,"Claim"),nodeId,revoking);
            else
                session = Call(provider,"ApplyGroupCollaboration",Get(remote,"Share"),nodeId,name,"127.0.0.1",application);
            result = Call(requester,"ReceiveGroupSession",id,session);
        }
        break;
    default:
        throw new ArgumentException("Unknown fixture operation");
}
Console.WriteLine(JsonSerializer.Serialize(result, json));
