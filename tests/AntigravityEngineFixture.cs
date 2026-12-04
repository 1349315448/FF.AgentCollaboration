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
            Console.InputEncoding=Console.OutputEncoding=new System.Text.UTF8Encoding(false);
            string line;
            string model="fixture-small", effort="low";
            object waitingPrompt=null;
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
                    if (method=="session/cancel")
                    {
                        if (waitingPrompt!=null)
                        {
                            File.AppendAllText("interrupt-phase2.fixture","cancelled\n");
                            Console.WriteLine(json.Serialize(new {jsonrpc="2.0",id=waitingPrompt,result=new {stopReason="cancelled"}}));
                            waitingPrompt=null;
                        }
                        continue;
                    }
                    if (method=="initialize")
                    {
                        result=new {protocolVersion=1,agentCapabilities=new {loadSession=true,sessionCapabilities=new {resume=new {},load=new {}}}};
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
                    if (method=="session/load")
                    {
                        Action<object> replay=update=>Console.WriteLine(json.Serialize(new {jsonrpc="2.0",method="session/update",
                            @params=new {sessionId=argsMap["sessionId"],update}}));
                        for(int i=1;i<=12;i++)
                        {
                            string text="REPLAY_QUESTION_"+i.ToString("D2");
                            if(i==11) text+=" | RETURN_HINT: PRESERVED_PLAIN_TEXT";
                            if(i==10) text="MSG_ID: 1234abcd | FROM_AGENT: Fixture Sender | REPLY_POLICY: required | TYPE: fixture | "+
                                "SUMMARY: REPLAY_CURRENT_BODY | HANDOFF_DOC: HIDDEN_DOCUMENT | ATTACH_FILES: HIDDEN_ATTACHMENT | RETURN_HINT: HIDDEN_HINT";
                            replay(new {sessionUpdate="user_message_chunk",content=new {text}});
                            if(i==12)
                            {
                                replay(new {sessionUpdate="agent_thought_chunk",content=new {text="HISTORY_TRACE_THOUGHT"}});
                                replay(new {sessionUpdate="tool_call",toolCallId="history-tool",title="HISTORY_TRACE_TOOL"});
                                replay(new {sessionUpdate="tool_call_update",toolCallId="history-tool",status="completed"});
                            }
                            replay(new {sessionUpdate="agent_message_chunk",content=new {text="REPLAY_ANSWER_"+i.ToString("D2")}});
                        }
                        replay(new {sessionUpdate="user_message_chunk",content=new {text=
                            "这是工作台绑定的会话。优先使用 ff_collab MCP 的 send_to_agent、report_task_status 和 receive_message。"+
                            "用 collab_call 调用其他协作命令，用 collab_help 查询参数。MCP 不可用时使用 FF.AgentCollaboration agent CLI。"+
                            "收到仅含 MSG_ID 的提醒时先领取正文，回信使用信封指定的对象和 replyTo。\n"+
                            "MSG_ID: 01234567 | FROM_AGENT: Fixture Sender | MSG: REPLAY_BODY | RETURN_HINT: HIDDEN_HINT"}});
                    }
                    if (method=="session/set_config_option")
                    {
                        if ((string)argsMap["configId"]=="model") model=(string)argsMap["value"];else effort=(string)argsMap["value"];
                        result=options();
                    }
                    if (method=="session/prompt")
                    {
                        File.AppendAllText("turns.fixture",json.Serialize(argsMap)+Environment.NewLine);
                        if (line.Contains("priority-current-turn"))
                        {
                            waitingPrompt=req["id"];
                            continue;
                        }
                        if (line.Contains("watchdog-first")) Thread.Sleep(Timeout.Infinite);
                        if (line.Contains("watchdog-stream"))
                        {
                            Console.WriteLine(json.Serialize(new {jsonrpc="2.0",method="session/update",@params=new
                                {sessionId=argsMap["sessionId"],update=new {sessionUpdate="agent_message_chunk",content=new {text="WATCHDOG_STREAM_FIRST"}}}}));
                            Thread.Sleep(Timeout.Infinite);
                        }
                        if (line.Contains("phase2-approval"))
                        {
                            Console.WriteLine(json.Serialize(new {jsonrpc="2.0",id=802,method="session/request_permission",
                                @params=new {sessionId=argsMap["sessionId"],toolCall=new {title="阶段二审批测试",rawInput=new {name="fixture"}},
                                    requiresExplicitConsent=line.Contains("explicit"),
                                    options=new[]{new {kind="allow_once",optionId="once"},new {kind="allow_always",optionId="always"}}}}));
                            File.AppendAllText("approval-phase2.fixture",Console.ReadLine()+Environment.NewLine);
                        }
                        if (line.Contains("receipt-hold-failure"))
                        {
                            Thread.Sleep(2800);
                            Console.WriteLine(json.Serialize(new {jsonrpc="2.0",id=req["id"],
                                error=new {code=-32000,message="fixture first-frame failure"}}));
                            continue;
                        }
                        if (line.Contains("rich-view-fixture"))
                        {
                            Action<object> notice=update=>Console.WriteLine(json.Serialize(new {jsonrpc="2.0",method="session/update",
                                @params=new {sessionId=argsMap["sessionId"],update}}));
                            notice(new {sessionUpdate="usage_update",used=164800,size=475000});
                            if (line.Contains("rich-view-fixture sticky"))
                                notice(new {sessionUpdate="agent_thought_chunk",content=new {text=new string('x',17000)+"。"}});
                            notice(new {sessionUpdate="agent_thought_chunk",content=new {text="已经确认入口。正在核对工具输出和本地文件链接。"}});
                            for (int i=1;i<=3;i++)
                            {
                                notice(new {sessionUpdate="tool_call",toolCallId="read-"+i,title="read_file",rawInput=new {path="fixture.cs"}});
                                notice(new {sessionUpdate="tool_call_update",toolCallId="read-"+i,status="completed",rawOutput="read completed"});
                            }
                            notice(new {sessionUpdate="tool_call",toolCallId="edit",title="apply_patch",rawInput=new {filePath="fixture.cs"}});
                            notice(new {sessionUpdate="tool_call_update",toolCallId="edit",status="completed",rawOutput="edit applied"});
                            notice(new {sessionUpdate="tool_call",toolCallId="failed",title="run_command",rawInput=new {command="dotnet test"}});
                            notice(new {sessionUpdate="tool_call_update",toolCallId="failed",status="failed",rawOutput="fixture compiler failure"});
                            notice(new {sessionUpdate="tool_call",toolCallId="build",title="run_command",rawInput=new {command="dotnet build"}});
                            notice(new {sessionUpdate="tool_call",toolCallId="collab",title="ff_collab send_to_agent",rawInput=new {target="@测试搭档"}});
                            notice(new {sessionUpdate="tool_call_update",toolCallId="collab",status="completed",rawOutput="queued"});
                            while (!File.Exists("rich-reply.release")) Thread.Sleep(40);
                            notice(new {sessionUpdate="tool_call_update",toolCallId="build",status="completed",rawOutput="build returned zero"});
                            string file=new Uri(Path.GetFullPath("协作 示例.cs")).AbsoluteUri;
                            string markdown="# 已完成变更\n\n这段文字包含 **重点**，并保留独立段落。\n\n"+
                                "- 校对命令结果\n- 核对步骤及回执\n\n| 步骤 | 结果 |\n| --- | --- |\n| 构建 | 通过 |\n\n"+
                                "```csharp\npublic static int Main() => 0;\n```\n\n"+
                                "[原始文件]("+file+"#L12) · [官方文档](https://example.com/)\n\n"+
                                "<img src=x onerror=\"window.richInjected=1\">\n\n";
                            notice(new {sessionUpdate="agent_message_chunk",content=new {text=markdown}});
                        }
                        if (line.Contains("trace-display-fixture"))
                        {
                            Action<object> notice=update=>Console.WriteLine(json.Serialize(new {jsonrpc="2.0",method="session/update",
                                @params=new {sessionId=argsMap["sessionId"],update}}));
                            notice(new {sessionUpdate="usage_update",used=164800,size=475000});
                            notice(new {sessionUpdate="agent_thought_chunk",content=new {text="第一句话。核对终端里超过列宽的中文测试："+new string('测',85)}});
                            Thread.Sleep(800);
                            for(int i=1;i<=3;i++)
                            {
                                var title=i==3 ? "检查返回值" : "读取文件"+i+new string('长',40);
                                notice(new {sessionUpdate="tool_call",toolCallId="tool-"+i,title,rawInput=new {file="fixture-"+i}});
                                Thread.Sleep(750);
                                notice(new {sessionUpdate="tool_call_update",toolCallId="tool-"+i,status=i==3?"failed":"completed",
                                    content=new[]{new {content=new {text=i==3?"权限不足":"返回内容-"+i}}}});
                            }
                            notice(new {sessionUpdate="agent_message_chunk",content=new {text="TRACE_FIXTURE_ANSWER"}});
                        }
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
