using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
void Check(bool yes, string test) { if (!yes) throw new Exception(test); Console.WriteLine("PASS " + test); }
if (args is ["--profiles"])
{
    foreach (var pr in Profile.All())
    {
        var hits = pr.Failures(0);
        var now = pr.Failures(Engine.Now - 3600);
        var q = await Codex.Read(pr);
        Console.WriteLine($"Profile {pr.Id}: historical={hits.Count} lastHour={now.Count} quotaRead={q.Owner.Length > 0} allowed={q.Allowed}");
        foreach (var f in Directory.GetFiles(Path.Combine(pr.Home, "thread-writer-locks"), "*.lock").Where(x => !x.EndsWith(".coordination.lock")).Take(4))
        {
            if (Writer.Loaded(f))
                Console.WriteLine("Writer OK");
        }
    }
    return;
}
if (args is not ["--trial" or "--goal", _, _])
    throw new ArgumentException("Use testflow.py for an isolated test or --profiles for a read-only profile check.");
var home = Path.GetFullPath(args[1]);
var tid = Guid.Parse(args[2]).ToString();
if (!File.Exists(Path.Combine(home, ".isolated-test")) || !home.Contains(@"\work\trial\") || Profile.All().Any(x => x.Home.Equals(home, StringComparison.OrdinalIgnoreCase))) throw new Exception();
if (!string.Equals(Environment.GetEnvironmentVariable("CODEX_HOME"), home, StringComparison.OrdinalIgnoreCase)
   || !Guid.TryParseExact(Directory.GetParent(home)?.Name, "N", out _)
   || !File.ReadAllText(Path.Combine(home, "config.toml")).Contains("http://127.0.0.1:"))
    throw new InvalidDataException("Expected the disposable local test profile.");
var p = new Profile(98, home);
void Sql(string file, string sql)
{
    using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(home, file + ".sqlite"), Pooling = false }.ToString());
    c.Open();
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    cmd.ExecuteNonQuery();
}
Check(p.Loaded(tid), "real Codex writer holds test thread");
Check(!p.Loaded(Guid.NewGuid().ToString()), "unloaded chat");
var blocked = Quota.Parse(JsonNode.Parse("""{"accountId":"tester","ordinaryUsageAllowed":false,"rateLimits":{"limitId":"codex","primary":{"usedPercent":100,"resetsAt":2000},"secondary":{"usedPercent":100,"resetsAt":4000}}}""")!, 1000);
Check(!blocked.Allowed && blocked.Next == 4045, "wait until both quotas reset");
Check(!Quota.Parse(JsonNode.Parse("""{"accountId":"tester","rateLimits":{"limitId":"codex","primary":{"usedPercent":0}}}""")!, 1000).Allowed, "no allowance field");
var dir = Path.Combine(home, "evaluation");
var allowed = new Quota("tester", true, 0, "ok");
var quota = blocked with { Next = Engine.Now + 10 };
long deadline = quota.Next;
int attempts = 0;
Engine Make() => new Engine(dir, _ => Task.FromResult(quota), (pr, f) => { attempts++; return Codex.Queue(pr, f); });
var e = Make();
Sql("state_5", $"UPDATE threads SET originator='Codex Desktop',thread_source='user',model_provider='openai',creator_account_id='tester' WHERE id='{tid}'");
if (args[0] == "--goal")
{
    var goal = p.GetGoal(tid)!;
    Check(goal.Status == "usage_limited", "Codex recorded a real quota-limited goal");
    var failure = p.Failures(0).Single();
    var start = failure.At - 1;
    e.Data.Since = start;
    await e.Poll(p, true);
    Check(e.Data.GoalsSince == null && attempts == 0 && e.Views[p.Id].Pending == 0, "goal checkbox defaults off");
    e.SetGoals(true);
    e = Make();
    Check(e.Data.GoalsSince != null && !failure.Eligible(e.Data.GoalsSince), "persisted opt-in excludes old goals");
    e.SetGoals(false);
    Check(Make().Data.GoalsSince == null, "opt-out survives restart");
    foreach (var status in new[] { "paused", "active", "blocked", "complete", "budget_limited" })
        Check(!(failure with
        {
            Goal = goal with
            {
                Status = status
            }
        }).Eligible(start), "ignore goal status " + status);
    Check(!(goal with
    {
        Used = 100000
    }).Eligible(failure.At), "exhausted goal budget");
    var changed = new Engine(dir + "-changed", _ => Task.FromResult(allowed), (_, _) => throw new Exception()) { MinimumAge = 0 };
    changed.Data.Since = start;
    changed.Data.GoalsSince = start;
    changed.Data.GoalStops[p.Key + "/" + tid + "/" + failure.Turn] = "previous-goal/0";
    await changed.Poll(p);
    Check(changed.Views[p.Id].Pending == 0 && p.GetGoal(tid) == goal, "changed goal never activated");
    // Set the clock boundary to before the synthetic HTTP failure, without changing Codex data.
    e = new Engine(dir, _ => Task.FromResult(quota), (pr, f) => { attempts++; return Codex.Queue(pr, f); }) { MinimumAge = 0 };
    e.Data.GoalsSince = start;
    e.Toggle(p.Id);
    await e.Poll(p, true);
    Check(attempts == 0 && e.Views[p.Id].Status == "Пауза", "disabled profile");
    e.Toggle(p.Id);
    await e.Poll(p);
    Check(attempts == 0 && e.Views[p.Id].Pending == 1 && p.GetGoal(tid) == goal, "goal waits for quota");
    quota = allowed;
    await e.Poll(p);
    Check(attempts == 0 && p.GetGoal(tid) == goal, "no premature goal activation");
    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, deadline - Engine.Now + 1)));
    await e.Poll(p);
    Console.WriteLine(e.Data.History.First().Text);
    Check(attempts == 1 && p.GetGoal(tid)?.Id == goal.Id && p.Advanced(failure), "one goal wake-up and confirmed new turn");
    Check(Make().Data.Handled.Count == 1, "persisted goal dispatch");
    return;
}
var epoch = Engine.Now - 100;
Sql("thread_history_1", $@"UPDATE thread_turns SET status='failed',completed_at={epoch},error_json='{{""codexErrorInfo"":""usageLimitExceeded""}}' WHERE thread_id='{tid}'");
await e.Poll(p);
Check(attempts == 0 && e.Views[p.Id].Pending == 0, "exclude pre-install failures");
e.Data.Since = epoch - 1;
e.Toggle(0);
e.Toggle(0);
Check(p.Failures(epoch - 1).Count == 1, "recognize exact quota event");
Sql("state_5", "UPDATE threads SET archived=1");
Check(p.Failures(epoch - 1).Count == 0, "archive excluded");
Sql("state_5", "UPDATE threads SET archived=0, thread_source='subagent'");
Check(p.Failures(epoch - 1).Count == 0, "subagent excluded");
Sql("state_5", "UPDATE threads SET thread_source='user'");
Sql("thread_history_1", "UPDATE thread_turns SET status='interrupted'");
Check(p.Failures(epoch - 1).Count == 0, "manual stop excluded");
Sql("thread_history_1", "UPDATE thread_turns SET status='failed',error_json='{}'");
Check(p.Failures(epoch - 1).Count == 0, "unknown error excluded");
Sql("thread_history_1", "UPDATE thread_turns SET error_json='{\"codexErrorInfo\":\"usageLimitExceeded\"}'");
Sql("thread_history_1", $"INSERT INTO thread_turns(thread_id,turn_id,rollout_ordinal,status) VALUES ('{tid}','manual',9999,'inProgress')");
Check(p.Failures(epoch - 1).Count == 0, "new user turn supersedes failure");
Sql("thread_history_1", "DELETE FROM thread_turns WHERE turn_id='manual'");
Sql("queue_1", $"INSERT INTO queued_items VALUES ('manual','{tid}','{{}}',0,1,1)");
Check(p.Queued(tid), "pending user message blocks delivery");
Sql("queue_1", "DELETE FROM queued_items WHERE id='manual'");
var alt = new Engine(dir + "-alt", _ => Task.FromResult(allowed with { Owner = "other" }), (_, _) => throw new Exception());
alt.Data.Since = epoch - 1;
await alt.Poll(p, true);
Check(alt.Data.History.First().Text.Contains("аккаунт"), "wrong account excluded");
await e.Poll(p);
Check(attempts == 0 && e.Views[p.Id].Pending == 1, "blocked while quota exhausted");
quota = allowed;
e.Toggle(p.Id);
await e.Poll(p, true);
Check(attempts == 0, "profile pause");
e.Toggle(p.Id);
await e.Poll(p);
Check(attempts == 0, "no early retry before deadline");
await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, deadline - Engine.Now + 1)));
await e.Poll(p);
Check(attempts == 1 && e.Data.History.First().Text.Contains("принял"), "actual CLI enqueued one continuation");
e = Make();
await e.Poll(p, true);
Check(attempts == 1 && e.Views[p.Id].Pending == 0, "durable deduplication after restart");
