using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

record Profile(int Id, string Home, string Provider = "openai")
{
    public string Key => $"{Id}|{Home.ToUpperInvariant()}";
    public static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static Profile[] All()
    {
        var a = JsonNode.Parse(File.ReadAllText(Path.Combine(Local, @"MultiCodex\config.json")))!["profiles"]!.AsArray()
            .Select(j => new Profile(int.Parse(j!["id"]!.ToString()), Path.GetFullPath(j["codexHome"]!.ToString()).TrimEnd('\\'))).OrderBy(x => x.Id).ToArray();
        if (a.Length == 0 || a.DistinctBy(x => x.Id).Count() != a.Length || a.DistinctBy(x => x.Home.ToUpperInvariant()).Count() != a.Length)
            throw new InvalidDataException("Ошибка списка профилей");
        return a;
    }
    public SqliteConnection Open(string db)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Home, db + ".sqlite"),
            Pooling = false,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 2
        }.ToString());
        c.Open();
        return c;
    }
    static SqliteCommand Query(SqliteConnection c, string sql, object value)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$v", value);
        return cmd;
    }
    public List<Failure> Failures(long since)
    {
        using var c = Open("thread_history_1");
        using var cmd = Query(c, @"SELECT t.thread_id,t.turn_id,t.completed_at,t.error_json
            FROM thread_turns t WHERE t.status='failed' AND t.completed_at >= $v
            AND t.error_json IS NOT NULL AND NOT EXISTS
            (SELECT 1 FROM thread_turns u WHERE u.thread_id=t.thread_id AND u.rollout_ordinal>t.rollout_ordinal)
            ORDER BY t.completed_at", since);
        using var r = cmd.ExecuteReader();
        var found = new List<Failure>();
        while (r.Read())
        {
            if (!Guid.TryParseExact(r.GetString(0), "D", out _) || !Guid.TryParseExact(r.GetString(1), "D", out _))
                continue;
            if (JsonNode.Parse(r.GetString(3))?["codexErrorInfo"]?.ToString() != "usageLimitExceeded")
                continue;
            var t = r.GetString(0);
            var owner = Owner(t);
            if (!string.IsNullOrWhiteSpace(owner))
                found.Add(new(t, r.GetString(1), r.GetInt64(2), owner, GetGoal(t)));
        }
        return found;
    }
    string? Owner(string thread)
    {
        using var c = Open("state_5");
        using var cmd = Query(c, @"SELECT creator_account_id FROM threads WHERE id=$v AND archived=0
         AND source='vscode' AND thread_source='user' AND originator IN ('Codex Desktop','codex_work_desktop')
         AND model_provider=$provider AND attached_thread_parent_id IS NULL", thread);
        cmd.Parameters.AddWithValue("$provider", Provider);
        return cmd.ExecuteScalar() as string;
    }
    public Goal? GetGoal(string thread)
    {
        using var db = Open("goals_1");
        using var cmd = Query(db, @"SELECT goal_id,status,created_at_ms,updated_at_ms,token_budget,tokens_used
            FROM thread_goals WHERE thread_id=$v", thread);
        using var r = cmd.ExecuteReader();
        return !r.Read() ? null : new Goal(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3),
            r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt64(5));
    }
    public bool Queued(string thread)
    {
        using var db = Open("queue_1");
        using var cmd = Query(db, "SELECT 1 FROM queued_items WHERE thread_id=$v LIMIT 1", thread);
        return cmd.ExecuteScalar() != null;
    }
    public bool SameWorkspace(string thread, string? cwd)
    {
        if (string.IsNullOrEmpty(cwd))
            return false;
        using var db = Open("state_5");
        using var cmd = Query(db, "SELECT cwd FROM threads WHERE id=$v AND archived=0", thread);
        static string Normalize(string path)
        {
            path = path.Replace('/', '\\');
            if (path.StartsWith(@"\\?\"))
                path = path[4..];
            return Path.TrimEndingDirectorySeparator(path);
        }
        return cmd.ExecuteScalar() is string expected &&
            string.Equals(Normalize(expected), Normalize(cwd), StringComparison.OrdinalIgnoreCase);
    }
    public bool Advanced(Failure f)
    {
        using var db = Open("thread_history_1");
        using var cmd = Query(db, @"SELECT 1 FROM thread_turns t JOIN thread_turns n ON n.thread_id=t.thread_id
          WHERE t.thread_id=$v AND t.turn_id=$turn AND n.rollout_ordinal>t.rollout_ordinal LIMIT 1", f.Thread);
        cmd.Parameters.AddWithValue("$turn", f.Turn);
        return cmd.ExecuteScalar() != null;
    }
    public bool Loaded(string id) => Writer.Loaded(Path.Combine(Home, "thread-writer-locks", id + ".lock"));
}
record Goal(string Id, string Status, long Created, long Updated, long? Budget, long Used)
{
    public bool Eligible(long at) => Status == "usage_limited" && !string.IsNullOrWhiteSpace(Id)
        && Created / 1000 <= at && Math.Abs(Updated / 1000 - at) <= 120 && (Budget == null || Budget > Used);
}
record Failure(string Thread, string Turn, long At, string Owner, Goal? Goal)
{
    public bool IsGoal => Goal?.Status == "usage_limited";
    public bool Eligible(long? enabledAt) => Goal == null || (Goal.Status == "complete" && Goal.Updated / 1000 < At)
        || (enabledAt is long since && At >= since && Goal.Eligible(At));
}
record Quota(string Owner, bool Allowed, long Next, string Summary)
{
    public static Quota Parse(JsonNode j, long now)
    {
        var d = j["rateLimitsByLimitId"]?["codex"] ?? j["rateLimits"]!;
        if (d["limitId"]?.ToString() != "codex" || string.IsNullOrWhiteSpace(j["accountId"]?.ToString()))
            throw new InvalidDataException("Квота неизвестна");
        var ok = j["ordinaryUsageAllowed"]?.GetValue<bool>() == true && d["rateLimitReachedType"] == null && d["spendControlReached"]?.GetValue<bool>() != true;
        var next = 0L;
        var parts = new List<string>();
        foreach (var name in new[] { "primary", "secondary" })
        {
            if (d[name] is not JsonNode w)
                continue;
            var used = w["usedPercent"]!.GetValue<int>();
            var reset = w["resetsAt"]?.GetValue<long>() ?? 0;
            parts.Add($"{Math.Clamp(100 - used, 0, 100)}%");
            if (used >= 100)
            {
                ok = false;
                if (reset > now)
                    next = Math.Max(next, reset + 45);
            }
        }
        if (parts.Count == 0)
            ok = false;
        return new(j["accountId"]!.ToString(), ok, next > 0 ? next : now + 600, string.Join("   /   ", parts));
    }
}
static partial class Codex
{
    public static string Binary()
    {
        var root = Path.Combine(Profile.Local, @"OpenAI\Codex\bin");
        return Directory.EnumerateDirectories(root).Select(x => Path.Combine(x, "codex.exe"))
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ?? throw new FileNotFoundException();
    }
    static Process Start(Profile p, params string[] args)
    {
        var si = new ProcessStartInfo(Binary())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        foreach (var a in args)
            si.ArgumentList.Add(a);
        foreach (var k in si.Environment.Keys.ToArray())
            if (k.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase))
                si.Environment.Remove(k);
        si.Environment["CODEX_HOME"] = p.Home;
        var proc = Process.Start(si)!;
        proc.BeginErrorReadLine();
        return proc;
    }
    static void Stop(Process proc)
    {
        try
        {
            proc.StandardInput.Close();
            if (!proc.WaitForExit(1200))
                proc.Kill(true);
        }
        catch { try { proc.Kill(true); } catch { } }
    }
    public static Task<Quota> Read(Profile p) => Rpc(p, async call =>
        Quota.Parse(await call("account/rateLimits/read", new
        {
            excludeResetCreditDetails = true
        }), Engine.Now));

    // The server owns the mutation. No objective or budget is supplied, so this never creates a goal.
    public static Task<bool> Activate(Profile p, Failure f, Func<bool> stillAllowed)
        => Rpc(p, async call =>
    {
        if (!f.IsGoal || f.Goal is not Goal expected || !expected.Eligible(f.At))
            return false;
        var before = (await call("thread/goal/get", new
        {
            threadId = f.Thread
        }))["goal"];
        if (before?["threadId"]?.ToString() != f.Thread || before["status"]?.ToString() != "usageLimited"
            || before["createdAt"]?.GetValue<long>() != expected.Created / 1000
            || before["tokenBudget"]?.GetValue<long>() != expected.Budget
            || before["tokensUsed"]?.GetValue<long>() != expected.Used)
            return false;
        if (!p.Loaded(f.Thread) || p.Queued(f.Thread) || !p.Failures(f.At).Contains(f) || !stillAllowed())
            return false;
        var after = (await call("thread/goal/set", new
        {
            threadId = f.Thread,
            status = "active",
            origin = "automatic"
        }))["goal"];
        return after?["threadId"]?.ToString() == f.Thread && after["status"]?.ToString() == "active"
            && after["createdAt"]?.GetValue<long>() == expected.Created / 1000
            && after["tokenBudget"]?.GetValue<long>() == expected.Budget;
    });

    static async Task<T> Rpc<T>(Profile p, Func<Func<string, object, Task<JsonNode>>, Task<T>> action)
    {
        using var proc = Start(p, "app-server", "--stdio");
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task Send(object obj) => await proc.StandardInput.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(obj));
        async Task<JsonNode> Reply(int id)
        {
            while (await proc.StandardOutput.ReadLineAsync(ct.Token) is string line)
            {
                var msg = JsonNode.Parse(line)!;
                if (msg["id"]?.ToString() == id.ToString())
                    return msg["result"] ?? throw new InvalidDataException("Ответ Codex");
            }
            throw new IOException();
        }
        try
        {
            await Send(new
            {
                id = 1,
                method = "initialize",
                @params = new
                {
                    clientInfo = new
                    {
                        name = "multicodex_resume",
                        version = "1.2.0"
                    }
                }
            });
            var path = (await Reply(1))["codexHome"]!.ToString();
            if (!string.Equals(path.TrimEnd('\\'), p.Home, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Другой профиль");
            await Send(new
            {
                method = "initialized"
            });
            int id = 1;
            return await action(async (method, args) =>
            {
                ++id;
                await Send(new
                {
                    id,
                    method,
                    @params = args
                });
                return await Reply(id);
            });
        }
        finally { Stop(proc); }
    }
    static string Continuation(Failure f)
    {
        var text = "Продолжи прерванную из-за лимита задачу с места остановки. Сначала проверь текущее состояние, не повторяй уже выполненные действия и соблюдай все предыдущие ограничения. Если задача уже завершена, ничего не меняй. [MCR-" + f.Turn[..8] + "]";
        if (f.IsGoal)
            text = "Продолжи текущую цель /goal после сброса лимита. Сверь состояние, не повторяй выполненное и соблюдай исходные ограничения. Если цель уже выполнена или остановлена, ничего не меняй. [MCR-" + f.Turn[..8] + "]";
        return text;
    }
    public static async Task<bool> Queue(Profile p, Failure f)
    {
        var text = Continuation(f);
        using var proc = Start(p, "queue", "--thread", f.Thread, "--message", text);
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var output = await proc.StandardOutput.ReadToEndAsync(timer.Token);
            await proc.WaitForExitAsync(timer.Token);
            return proc.ExitCode == 0 && output.Contains(f.Thread, StringComparison.OrdinalIgnoreCase);
        }
        finally { Stop(proc); }
    }
}
// Windows Restart Manager reports processes that hold the per-thread file. No lock is taken or broken.
static class Writer
{
    [StructLayout(LayoutKind.Sequential)]
    struct Unique
    {
        public int Pid; public System.Runtime.InteropServices.ComTypes.FILETIME Started;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Entry
    {
        public Unique Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Application;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
        public uint Type, Status, Session, Restartable;
    }
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint handle, uint flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint h, uint n, string[] files, uint count, IntPtr apps, uint ns, IntPtr services);
    [DllImport("rstrtmgr.dll")] static extern int RmGetList(uint h, out uint need, ref uint count, [In, Out] Entry[] list, ref uint flags);
    [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint h);
    public static bool Loaded(string path)
    {
        if (!File.Exists(path) || RmStartSession(out var h, 0, new StringBuilder(33)) != 0)
            return false;
        try
        {
            if (RmRegisterResources(h, 1, [path], 0, IntPtr.Zero, 0, IntPtr.Zero) != 0)
                return false;
            uint n = 8, f = 0;
            var list = new Entry[n];
            if (RmGetList(h, out _, ref n, list, ref f) != 0)
                return false;
            for (int i = 0; i < n; i++)
            {
                try
                {
                    using var proc = Process.GetProcessById(list[i].Process.Pid);
                    if (proc.ProcessName.Equals("codex", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (ArgumentException) { }
            }
            return false;
        }
        finally { RmEndSession(h); }
    }
}
