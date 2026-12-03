using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.Collections.Generic;
using System.Web.Script.Serialization;

internal static class AntigravityEngineFixture
{
    private static int Main(string[] args)
    {
        string scenario = Environment.GetEnvironmentVariable("FF_TEST_AGY_QUOTA");
        string query = string.Join(" ", args);
        var json = new JavaScriptSerializer();
        if (Array.IndexOf(args,"--input-format")>=0)
        {
            string line;
            while ((line=Console.ReadLine())!=null)
            {
                dynamic command=json.DeserializeObject(line);
                string type=(string)command["request"]["type"];
                if (type!="initialize" && type!="get_usage_info") return 5;
                object result=type=="initialize"?(object)new {initialized=true}:new {
                    usage=new { userQuota=new { remaining=0,total=100,percentage=100,unit="Credits" },
                        addOnQuota=new { remaining=12.75,unit="Credits" } },
                    session=new {total_credits=888} };
                Console.WriteLine(json.Serialize(new {type="control_response",response=new {
                    request_id=command["request_id"],subtype="success",response=result}}));
            }
            return 0;
        }
        if (query == "acp")
        {
            string line;
            string model="fixture-small", effort="low";
            Func<object> options=()=>new {configOptions=new object[]{
                new {id="model",currentValue=model,options=new[]{new {value="fixture-small",name="Small"},new {value="fixture-large",name="Large"}}},
                new {id="reasoning_effort",currentValue=effort,options=new[]{new {value="low",name="Low"},new {value="high",name="High"}}}
            }};
            while ((line = Console.ReadLine()) != null)
            {
                var req = (Dictionary<string,object>)json.DeserializeObject(line);
                object result = new { protocolVersion = 1 };
                var argsMap=(Dictionary<string,object>)req["params"];
                if (File.Exists("platform.fixture"))
                {
                    string method=(string)req["method"];
                    if (method=="initialize")
                    {
                        result=new {protocolVersion=1,agentCapabilities=new {loadSession=true}};
                        if (argsMap.ContainsKey("clientInfo")) File.AppendAllText("acp-handshakes.fixture","hello\n");
                    }
                    if ((method=="session/new" || method=="session/load") && argsMap.ContainsKey("mcpServers"))
                    {
                        foreach (Dictionary<string,object> server in (object[])argsMap["mcpServers"])
                        {
                            if ((string)server["name"]!="ff_collab") continue;
                            var forwarded=new Dictionary<string,bool>();
                            foreach (Dictionary<string,object> field in (object[])server["env"])
                            {
                                string key=(string)field["name"];
                                var value=(string)field["value"];
                                forwarded[key]=!string.IsNullOrEmpty(value) && value==Environment.GetEnvironmentVariable(key);
                            }
                            // Preserve the names and matches for assertions without storing the grant.
                            File.WriteAllText("acp-servers.fixture",json.Serialize(new {
                                name=server["name"],args=server["args"],env=forwarded,
                                launchEnvironmentCleared=Environment.GetEnvironmentVariable("FF_DSH_MCP_SERVERS")==null}));
                        }
                    }
                    if (method=="session/new")
                    {
                        string sid=Guid.NewGuid().ToString();
                        File.WriteAllText(sid+".agy-history","fixture conversation");
                        result=new {sessionId=sid,configOptions=((dynamic)options()).configOptions};
                    }
                    if (method=="session/load") result=options();
                    if (method=="session/set_config_option")
                    {
                        if ((string)argsMap["configId"]=="model") model=(string)argsMap["value"];else effort=(string)argsMap["value"];
                        result=options();
                    }
                    if (method=="session/prompt")
                    {
                        File.AppendAllText("turns.fixture",json.Serialize(argsMap)+Environment.NewLine);
                        if (line.Contains("keyboard-approval-fixture"))
                        {
                            var approval=new {jsonrpc="2.0",id=801,method="session/request_permission",
                                @params=new {sessionId=argsMap["sessionId"],toolCall=new {title="keyboard fixture"},
                                    options=new[]{new {kind="allow_once",optionId="once"}}}};
                            Console.WriteLine(json.Serialize(approval));
                            File.WriteAllText("approval-response.fixture",Console.ReadLine());
                        }
                        result=new {stopReason="end_turn"};
                    }
                }
                if ((string)req["method"] == "session/list")
                {
                    var sessions = new List<object>();
                    var catalog = Path.Combine((string)((Dictionary<string,object>)req["params"])["cwd"],"agy-catalog.fixture");
                    if (File.Exists("platform.fixture"))
                    {
                        string project=(string)argsMap["cwd"];
                        foreach (var file in Directory.GetFiles(project,"*.agy-history"))
                            sessions.Add(new {sessionId=Path.GetFileNameWithoutExtension(file),cwd=project,title="fixture history"});
                    }
                    else if (File.Exists(catalog))
                        foreach (var entry in File.ReadAllLines(catalog))
                        {
                            var fields=entry.Split('|');
                            sessions.Add(new {sessionId=fields[0],cwd=fields[1],title="fixture history"});
                        }
                    result = new { sessions };
                }
                Console.WriteLine(json.Serialize(new { jsonrpc="2.0",id=req["id"],result }));
            }
            return 0;
        }
        if (query == "help usage")
        {
            Console.WriteLine(File.Exists(scenario + ".old") ? "Unknown command usage" : "Usage: agy usage [flags]\n  --json");
            return 0;
        }
        if (query == "--help")
        {
            Console.WriteLine(File.Exists(scenario + ".no-print") ? "Usage: agy" : "--print --output-format --disable-slash-commands");
            return 0;
        }
        if (query == "usage --json" && File.Exists(scenario + ".old")) return 2;
        if (query == "usage --json" || query == "--print /usage --output-format json")
        {
            if (File.Exists(scenario + ".signedout"))
            {
                Console.Error.WriteLine("Please sign in to view account usage.");
                return 1;
            }
            Console.WriteLine(File.ReadAllText(scenario));
            return 0;
        }
        if (query == "--print /credits --output-format json")
        {
            Console.WriteLine(File.ReadAllText(scenario + ".credits"));
            return 0;
        }
        if (args.Length == 1 && args[0] == "--version")
        {
            Console.WriteLine("1.5.18");
            return 0;
        }
        if (args.Length == 1 && args[0] == "models")
        {
            if (File.Exists("signed-out.fixture"))
            {
                Console.Error.WriteLine("Error: Please sign in to view available models. Launch the CLI without arguments to sign in.");
                return 1;
            }
            Console.WriteLine("gemini-3.8-flash        Gemini 3.8 Flash");
            Console.WriteLine("example-model");
            return 0;
        }
        int overlayAt = Array.IndexOf(args,"--add-dir");
        if (overlayAt>=0)
        {
            int resumeAt=Array.IndexOf(args,"--conversation");
            var id=resumeAt<0 ? Guid.NewGuid().ToString("D") : args[resumeAt+1];
            if (resumeAt>=0 && !File.Exists(id+".agy-history")) return 2;
            File.WriteAllText(id+".agy-history","test conversation");
            dynamic hook=json.DeserializeObject(File.ReadAllText(Path.Combine(args[overlayAt+1],".agents","hooks.json")));
            string hookCommand=(string)hook["ff-workbench-session"]["SessionStart"][0]["command"];
            var start=new ProcessStartInfo(Environment.GetEnvironmentVariable("COMSPEC"),"/d /s /c \""+hookCommand+"\"")
                {UseShellExecute=false,RedirectStandardInput=true};
            using(var callback=Process.Start(start))
            {
                callback.StandardInput.WriteLine(json.Serialize(new {hookEventName="SessionStart",conversationId=id}));
                callback.StandardInput.Close();
                callback.WaitForExit();
                File.WriteAllText("agy-hook-status.txt", callback.ExitCode.ToString());
                if(callback.ExitCode!=0) return 3;
            }
        }
        if (args.Length > 0)
            File.WriteAllLines("agy-launch.txt", args);
        Console.WriteLine("Antigravity fixture ready");
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }
}
