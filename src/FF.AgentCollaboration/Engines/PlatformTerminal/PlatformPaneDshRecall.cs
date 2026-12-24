using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    internal sealed record DshPlan(bool Split,Func<bool> Recheck,Func<string> ReadHints);
    internal delegate DshPlan? DshPlanner(WorkbenchStore db,AgentWindow window,string root,string input,string? id,bool preserve);

    private sealed partial class PaneRuntime
    {
        internal DshPlanner? Planner {get;init;}
        private bool selectedDshHistory;

        private async Task<string> PrepareDshInput(string input,string? id,int count,bool retry,CancellationToken ct)
        {
            if(Planner==null || !Path.IsPathFullyQualified(root??"")) return "";
            try
            {
                using var db=Database();
                var window=db.Caller(grant);
                if(window.Engine!="dsh" || window.Session!=session) return "";
                bool preserve=selectedDshHistory || retry || count>1;
                selectedDshHistory=false;
                var plan=Planner(db,window,root!,input,id,preserve);
                if(plan==null) return "";
                if(plan.Split)
                {
                    using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct,turn);
                    limit.CancelAfter(TimeSpan.FromSeconds(100));
                    Console.WriteLine("正在为独立任务切换会话…");
                    await sessions.Switch(new("new"),rpc,db,window,()=>introduced=false,RenderUpdate,limit.Token,
                        plan.Recheck);
                }
                return plan.ReadHints();
            }
            catch(Exception e) when(e is WorkbenchError or EngineRpcError or IOException or OperationCanceledException
                or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException or UnauthorizedAccessException
                or HttpRequestException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                // No prompt has been sent. Submit once to the currently bound driver, never replay a model request.
                if(!turn.IsCancellationRequested && !ct.IsCancellationRequested)
                    display.ErrorNotice("召回准备失败，将使用当前会话提交一次，可能包含较长历史（"+e.GetType().Name+"）。");
                return "";
            }
        }

        private void FinishDshInput()
        {
            if(Planner==null || !Path.IsPathFullyQualified(root??"")) return;
            try
            {
                using var db=Database();
                db.EndDshTurn(grant,session);
            }
            catch(Exception e) when(e is Microsoft.Data.Sqlite.SqliteException or WorkbenchError or IOException)
            {
                Console.WriteLine("本轮结束标记未保存，下次沿用会话。");
            }
        }
    }
}
