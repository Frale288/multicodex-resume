using System.Text.Json;
using System.Text.Json.Nodes;

partial class Engine
{
    sealed class Job(string thread)
    {
        public string Thread { get; } = thread;
        public CancellationTokenSource Cancel { get; } = new();
        public Task Work { get; set; } = Task.CompletedTask;
    }

    readonly Dictionary<int, Job> jobs = [];
    public string? Running(int id)
    {
        lock (Sync)
            return jobs.GetValueOrDefault(id)?.Thread;
    }
    public void StopJob(int id)
    {
        lock (Sync)
            jobs.GetValueOrDefault(id)?.Cancel.Cancel();
    }
    public Task[] StopAll()
    {
        lock (Sync)
        {
            Exit = true;
            foreach (var job in jobs.Values)
                job.Cancel.Cancel();
            return jobs.Values.Select(j => j.Work).ToArray();
        }
    }
    public void SetBackground(bool enabled)
    {
        lock (Sync)
        {
            if (enabled == Data.BackgroundSince.HasValue)
                return;
            Data.BackgroundSince = enabled ? Now + 1 : null;
            Record(0, enabled ? "Фоновый режим включён для новых остановок" : "Фоновый режим выключен");
        }
    }
    bool MayStart(Profile p, Failure f)
    {
        lock (Sync)
            return !Off(p.Id) && f.Eligible(Data.GoalsSince) &&
                Data.BackgroundSince is long since && f.At >= since;
    }
    // Called under Sync after the dispatch was persisted. Keep polling other profiles during long turns.
    void Launch(Profile p, Failure f)
    {
        var job = new Job(f.Thread);
        jobs.Add(p.Id, job);
        job.Work = Task.Run(async () =>
        {
            var result = "Фон · проверьте чат";
            try
            {
                result = await Codex.Background(p, f, () => MayStart(p, f), job.Cancel.Token);
            }
            catch (OperationCanceledException)
            {
                result = job.Cancel.IsCancellationRequested ? "Фон · остановлено" : "Фон · истекло время подключения";
            }
            catch (Exception)
            {
                result = "Фон · не удалось подтвердить выполнение, без повтора";
            }
            finally
            {
                lock (Sync)
                {
                    jobs.Remove(p.Id);
                    job.Cancel.Dispose();
                    if (Views.TryGetValue(p.Id, out var row))
                        Views[p.Id] = row with
                        {
                            Status = Off(p.Id) ? "Пауза" : "Наблюдение"
                        };
                    Record(p.Id, result + " · " + f.Thread[..8]);
                }
                if (!Exit)
                    Notify?.Invoke(p.Id, result + " · " + f.Thread[..8]);
            }
        });
    }
}

static partial class Codex
{
    // One temporary stdio server owns one unloaded thread. Never change sandbox or approval settings.
    public static async Task<string> Background(Profile p, Failure f, Func<bool> enabled, CancellationToken stop)
    {
        const string changed = "Фон · состояние изменилось, откройте чат";
        const string interactive = "Фон · нужен ответ или разрешение в Codex";
        if (!enabled() || p.Loaded(f.Thread) || p.Queued(f.Thread) || !p.Failures(f.At).Contains(f))
            return changed;

        using var proc = Start(p, "app-server", "--stdio");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        int serial = 0;
        string? activeTurn = null;
        bool submitted = false;
        var early = new Queue<JsonNode>();

        async Task Send(object data) =>
            await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(data).AsMemory(), timeout.Token);

        async Task<JsonNode> Next()
        {
            var line = await proc.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
            var msg = JsonNode.Parse(line)!;
            // Server requests require an interactive client. Do not manufacture an approval or a response.
            if (msg["method"] != null && msg["id"] != null)
                throw new NeedsInput();
            return msg;
        }
        async Task<JsonNode> Call(string method, object args)
        {
            var id = ++serial;
            await Send(new
            {
                id,
                method,
                @params = args
            });
            while (true)
            {
                var msg = await Next();
                if (msg["id"]?.ToString() == id.ToString())
                    return msg["result"] ?? throw new InvalidDataException("Codex rejected request");
                if (msg["method"]?.ToString() is "turn/started" or "turn/completed" && msg["params"]?["threadId"]?.ToString() == f.Thread)
                    early.Enqueue(msg);
            }
        }
        try
        {
            var init = await Call("initialize", new
            {
                clientInfo = new
                {
                    name = "multicodex_resume",
                    version = "1.2.0"
                }
            });
            if (!string.Equals(init["codexHome"]?.ToString().TrimEnd('\\'), p.Home, StringComparison.OrdinalIgnoreCase))
                return changed;
            await Send(new
            {
                method = "initialized"
            });
            if (!enabled() || p.Loaded(f.Thread) || p.Queued(f.Thread) || !p.Failures(f.At).Contains(f))
                return changed;
            var session = await Call("thread/resume", new
            {
                threadId = f.Thread,
                excludeTurns = true
            });
            var thread = session["thread"];
            if (session["modelProvider"]?.ToString() != p.Provider || !p.SameWorkspace(f.Thread, session["cwd"]?.ToString()) || thread?["id"]?.ToString() != f.Thread || early.Count != 0 || !enabled() ||
                p.Queued(f.Thread) || !p.Failures(f.At).Contains(f) || p.Advanced(f))
                return changed;
            if (f.IsGoal)
            {
                var goal = (await Call("thread/goal/get", new
                {
                    threadId = f.Thread
                }))["goal"];
                if (goal?["threadId"]?.ToString() != f.Thread || goal["status"]?.ToString() != "usageLimited"
                    || goal["createdAt"]?.GetValue<long>() != f.Goal!.Created / 1000
                    || goal["tokenBudget"]?.GetValue<long>() != f.Goal.Budget
                    || goal["tokensUsed"]?.GetValue<long>() != f.Goal.Used
                    || !p.Failures(f.At).Contains(f) || p.Queued(f.Thread) || !enabled())
                    return changed;
                submitted = true;
                // This server owns the thread, so setting the goal active already schedules the next turn.
                var active = (await Call("thread/goal/set", new
                {
                    threadId = f.Thread,
                    status = "active",
                    origin = "automatic"
                }))["goal"];
                if (active?["threadId"]?.ToString() != f.Thread || active["status"]?.ToString() != "active")
                    return changed;
            }
            else
            {
                submitted = true;
                var result = await Call("turn/start", new
                {
                    threadId = f.Thread,
                    input = new[] { new { type = "text", text = Continuation(f), text_elements = Array.Empty<object>() } }
                });
                activeTurn = result["turn"]?["id"]?.ToString() ?? throw new InvalidDataException();
                timeout.CancelAfter(Timeout.Infinite);
            }

            while (true)
            {
                var msg = early.Count > 0 ? early.Dequeue() : await Next();
                var method = msg["method"]?.ToString();
                if (method is not ("turn/started" or "turn/completed"))
                    continue;
                var args = msg["params"]!;
                if (args["threadId"]?.ToString() != f.Thread)
                    continue;
                var turn = args["turn"]!;
                if (method == "turn/started")
                {
                    activeTurn = turn["id"]?.ToString();
                    timeout.CancelAfter(Timeout.Infinite);
                    continue;
                }
                if (activeTurn != null && turn["id"]?.ToString() != activeTurn)
                    continue;
                activeTurn = null;
                if (turn["error"]?["codexErrorInfo"]?.ToString() == "usageLimitExceeded")
                    return "Фон · снова достигнут лимит";
                if (turn["status"]?.ToString() != "completed")
                    return "Фон · ход прерван, проверьте чат";
                if (!f.IsGoal)
                    return "Фон · ход завершён";
                var current = p.GetGoal(f.Thread);
                if (current?.Id != f.Goal!.Id || current.Status != "active")
                    return current?.Status == "complete" ? "Фон · цель выполнена" : "Фон · цель остановлена";
                // Stay attached for autonomous goal turns, but never synthesize a second wake-up.
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
            }
        }
        catch (NeedsInput) { return interactive; }
        finally
        {
            if (submitted && activeTurn != null)
            {
                try
                {
                    var interrupt = JsonSerializer.Serialize(new
                    {
                        id = ++serial,
                        method = "turn/interrupt",
                        @params = new
                        {
                            threadId = f.Thread,
                            turnId = activeTurn
                        }
                    });
                    await proc.StandardInput.WriteLineAsync(interrupt).WaitAsync(TimeSpan.FromSeconds(1));
                }
                catch (Exception) { }
            }
            Stop(proc);
        }
    }
    sealed class NeedsInput : Exception
    {
    }
}
