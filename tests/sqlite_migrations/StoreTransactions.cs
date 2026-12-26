using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

// 仅在新建的合成目录运行。使用真实表、真实守卫和独立连接，不启动宿主。
internal static class StoreTransactions
{
    internal static void Run(string root)
    {
        if (Directory.Exists(root)) throw new InvalidOperationException("需要未使用的测试目录");
        Directory.CreateDirectory(root);
        string project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        string handoffs = Directory.CreateDirectory(Path.Combine(root, "handoffs")).FullName;
        string archives = Directory.CreateDirectory(Path.Combine(root, "archives")).FullName;
        static string Id() => Guid.NewGuid().ToString("N");
        static void Check(bool ok, string context)
        {
            if (!ok) throw new InvalidOperationException(context);
        }
        static void Reject<T>(Action run, Func<T,bool> expected) where T:Exception
        {
            try { run(); }
            catch (T e) when (expected(e)) { return; }
            throw new InvalidOperationException($"应抛出 {typeof(T).Name}");
        }

        using var inspector = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "workbench.sqlite"), Pooling = false, Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        long Count(string table)
        {
            using var command = inspector.CreateCommand();
            command.CommandText = $"SELECT count(*) FROM {table}";
            return (long)command.ExecuteScalar()!;
        }
        void Sql(string sql)
        {
            using var command = inspector.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        string topic, first = Id(), second = Id(), grant = WorkbenchStore.NewGrant();
        string request = Id(), post, delivery;
        var input = new ChatInput("唯一落库", [second], [], RequestId:request);
        using (var state = new WorkbenchStore(root,true))
        {
            state.Initialize(project,handoffs,archives,true);
            inspector.Open();
            topic = state.SaveTopic(null,new("测试小组",project,null,null)).Id;
            void Start(string id,string name,string token)
            {
                var window = new AgentWindow(id,name,"codex",project,null,null,null,null,true,false,topic);
                state.AddWindow(window);
                state.Start(window,token);
            }
            Start(first,"发送者",grant);
            Start(second,"接收者",WorkbenchStore.NewGrant());
            state.SetTopicLeader(topic,first);
            Check(state.Caller(grant).IsLeader && state.Windows().Count == 2, "窗口授权");
            state.SetSetting("fixture","before");
            using var other = new WorkbenchStore(root);
            Reject<ArithmeticException>(() => state.ChangePlugin(() =>
            {
                state.SetSetting("fixture","uncommitted");
                state.SaveSecretPermissions(first,new(true,true));
                Check(state.Caller(grant).AllowSecretAccess && state.Setting("fixture") == "uncommitted", "同事务读己写");
                Check(!other.Caller(grant).AllowSecretAccess && other.Setting("fixture") == "before", "未提交数据隔离");
                Reject<InvalidOperationException>(() => Task.Run(() => state.Windows()).GetAwaiter().GetResult(), _=>true);
                throw new ArithmeticException("回调故障");
            }), e=>e.Message=="回调故障");
            Check(!state.Caller(grant).AllowSecretAccess && state.Setting("fixture") == "before", "回调回滚");
            Console.WriteLine("PASS shared transaction / isolation / thread / callback rollback");

            Sql("""
                CREATE TRIGGER reject_secret BEFORE UPDATE ON secret_permissions
                BEGIN SELECT RAISE(ABORT,'reject_secret'); END;
                CREATE TRIGGER reject_insert BEFORE INSERT ON secret_permissions
                BEGIN SELECT RAISE(ABORT,'reject_secret'); END;
                """);
            Reject<SqliteException>(() => state.ChangePlugin(()=>
            {
                state.SetSetting("fixture","rollback");
                state.SaveSecretPermissions(first,new(true,true));
            }), e=>e.SqliteExtendedErrorCode==1811 && e.Message.Contains("reject_secret"));
            Check(other.Setting("fixture")=="before" && !other.Caller(grant).AllowSecretAccess,"跨域写入失败");
            Sql("DROP TRIGGER reject_secret; DROP TRIGGER reject_insert");
            state.ChangePlugin(()=>
            {
                state.SetSetting("fixture","committed");
                state.SaveSecretPermissions(first,new(true,true));
            });
            Check(other.Setting("fixture")=="committed" && other.Caller(grant).AllowSecretAccess, "跨域一次提交");
            Console.WriteLine("PASS setting / permissions fail then commit");
            Sql("""
                CREATE TRIGGER reject_second BEFORE INSERT ON chat_delivery
                WHEN EXISTS (SELECT 1 FROM chat_delivery WHERE post=NEW.post)
                BEGIN SELECT RAISE(ABORT,'reject_second'); END;
                """);
            Reject<SqliteException>(()=>state.PostUserChat(topic,new("回滚",[first,second],[],RequestId:Id()),[]),
                e=>e.SqliteExtendedErrorCode==1811 && e.Message.Contains("reject_second"));
            Check(Count("chat_post")==0 && Count("chat_delivery")==0 && Count("inbox")==0, "第二个回执失败必须整体回滚");
            Sql("DROP TRIGGER reject_second");
            Console.WriteLine("PASS rollback on second chat receipt");

            T[] Race<T>(Func<WorkbenchStore,T> operation)
            {
                using var ready = new Barrier(2);
                var workers = Enumerable.Range(0,2).Select(_=>Task.Run(()=>
                {
                    using var peer = new WorkbenchStore(root);
                    if (!ready.SignalAndWait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
                    return operation(peer);
                })).ToArray();
                return Task.WhenAll(workers).GetAwaiter().GetResult();
            }
            post = Race(db=>db.PostUserChat(topic,input,[])).Distinct().Single();
            Check(Count("chat_post")==1 && Count("chat_delivery")==1 && Count("inbox")==1, "重复请求唯一入库");
            var query = new TopicChatQuery(null,null,null,10,topic,null);
            Check(state.ListTopicChat(grant,query).Messages.Single().Id==post, "话题授权投影");
            delivery = state.ChatHistory(topic).Single().Receipts.Single().Id;
            Check(state.SnapshotInboxes().Items[second].Single().Id==delivery, "快照投递");
            Check(Race(db=>db.ClaimMessage(delivery,true)).Count(ok=>ok)==1, "竞争认领");
            Check(state.Preview(delivery).State=="writing","写入中");
            Console.WriteLine("PASS concurrent same request / snapshot / single claimant");
            other.Offline(first);
            Reject<WorkbenchError>(()=>state.ListTopicChat(grant,query),e=>e.Failure==WorkbenchFailure.Forbidden);
            Reject<WorkbenchError>(()=>state.Send(grant,second,"撤权后发送",[],null,null,false),e=>e.Failure==WorkbenchFailure.Forbidden);
            Check(Count("inbox")==1, "撤权后不能发送");
            Console.WriteLine("PASS revoked caller read and write");
        }
        inspector.Close();
        using (var restarted = new WorkbenchStore(root))
        {
            restarted.Initialize(project,handoffs,archives,true);
            inspector.Open();
            restarted.Start(restarted.Window(second),WorkbenchStore.NewGrant());
            Check(restarted.Preview(delivery).State=="delivery_uncertain", "重启保留待核对");
            Check(restarted.PostUserChat(topic,input,[])==post && !restarted.ClaimMessage(delivery,true), "丢回执不重投");
            Check(restarted.ConfirmLateReceipt(delivery) && !restarted.ConfirmLateReceipt(delivery), "迟到回执只结案一次");
            Check(restarted.Preview(delivery).State=="delivered" && Count("chat_delivery")==1 && Count("inbox")==1,"结案无重复");
            Console.WriteLine("PASS reopen / lost response / uncertain delivery / late receipt");
        }
    }
}
