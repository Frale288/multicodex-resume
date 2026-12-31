using System.Text.Json;
record Notice(long At, int Profile, string Text);
class Options
{
    // Keep a stopped goal tied to the original failure even if someone clears the goal while waiting.
    public Dictionary<string, string> GoalStops { get; set; } = [];
    public long? BackgroundSince
    {
        get; set;
    }
    public long? GoalsSince
    {
        get; set;
    }
    public long Since { get; set; } = Engine.Now + 1;
    public bool Paused
    {
        get; set;
    }
    public HashSet<int> Disabled { get; set; } = [];
    public Dictionary<string, long> Handled { get; set; } = [];
    public List<Notice> History { get; set; } = [];
}
record View(int Id, string Status, string Quota, int Pending, string Checked);
partial class Engine
{
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static string Stamp(long epoch) => DateTimeOffset.FromUnixTimeSeconds(epoch).ToLocalTime().ToString("dd.MM HH:mm");
    readonly string path;
    public readonly Options Data;
    public readonly object Sync = new();
    public readonly Dictionary<int, View> Views = [];
    readonly Dictionary<string, long> retry = [];
    readonly Dictionary<string, string> quotas = [];
    readonly Dictionary<string, long> quotaTimes = [];
    readonly Func<Profile, Task<Quota>> read;
    readonly Func<Profile, Failure, Task<bool>> send;
    public Action<int, string>? Notify = null;
    public volatile bool Exit = false;
    public Engine(string folder, Func<Profile, Task<Quota>>? probe = null, Func<Profile, Failure, Task<bool>>? deliver = null)
    {
        Directory.CreateDirectory(folder);
        path = Path.Combine(folder, "status.json");
        read = probe ?? Codex.Read;
        send = deliver ?? Codex.Queue;
        Data = File.Exists(path) ? JsonSerializer.Deserialize<Options>(File.ReadAllText(path)) ?? throw new InvalidDataException() : new();
        if (Data.Since <= 0)
            throw new InvalidDataException();
        Save();
    }
    void Save()
    {
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".new", path, true);
    }
    void Record(int id, string text)
    {
        Data.History.Insert(0, new(Now, id, text));
        if (Data.History.Count > 150)
            Data.History.RemoveRange(150, Data.History.Count - 150);
        Save();
    }
    public void SetGoals(bool enabled)
    {
        lock (Sync)
        {
            if (enabled == Data.GoalsSince.HasValue)
                return;
            Data.GoalsSince = enabled ? Now + 1 : null;
            Record(0, enabled ? "Автовозобновление /goal включено" : "Автовозобновление /goal выключено");
        }
    }
    public void Toggle(int id)
    {
        lock (Sync)
        {
            if (id == 0)
                Data.Paused = !Data.Paused;
            else if (!Data.Disabled.Remove(id))
                Data.Disabled.Add(id);
            Record(id, Off(id) ? "Наблюдение приостановлено" : "Наблюдение включено");
        }
    }
    public bool Off(int id) => Exit || Data.Paused || Data.Disabled.Contains(id);
    public void Error(int id, string text)
    {
        lock (Sync)
        {
            if (Views.GetValueOrDefault(id)?.Status != text)
                Record(id, text);
            Views[id] = new(id, text, "—", 0, DateTime.Now.ToString("HH:mm:ss"));
        }
    }
    public void Skip(int id)
    {
        var p = Profile.All().Single(x => x.Id == id);
        lock (Sync)
        {
            foreach (var f in p.Failures(Data.Since))
                Data.Handled[Key(p, f)] = Now;
            Record(id, "Отменены текущие ожидания");
        }
    }
    static string Key(Profile p, Failure f) => p.Key + "/" + f.Thread + "/" + f.Turn;
    // In the integration test only, use a short wait instead of consuming real quota.
    internal int MinimumAge { get; init; } = 60;
    async Task<string> ResumeGoal(Profile p, Failure f)
    {
        bool Enabled()
        {
            lock (Sync)
                return !Off(p.Id) && f.Eligible(Data.GoalsSince);
        }
        if (!await Codex.Activate(p, f, Enabled))
            return "Активация /goal не подтверждена";
        // A loaded Codex client may pick up the activation itself. Never send a second prompt in that case.
        for (int i = 0; i < 8; i++)
        {
            if (p.Advanced(f))
                return "/goal · новый ход начат";
            await Task.Delay(250);
        }
        var active = p.GetGoal(f.Thread);
        if (active == null || active.Id != f.Goal!.Id || active.Created != f.Goal.Created || active.Status != "active"
            || active.Budget != f.Goal.Budget || active.Used != f.Goal.Used || !p.Loaded(f.Thread)
            || p.Queued(f.Thread) || !p.Failures(f.At).Contains(f with
            {
                Goal = active
            }) || !Enabled())
            return p.Advanced(f) ? "/goal · новый ход начат" : "/goal · состояние изменилось, без сообщения";
        if (!await send(p, f))
            return "/goal · доставка не подтверждена";
        for (int i = 0; i < 30 && !Exit; i++)
        {
            await Task.Delay(500);
            if (p.Advanced(f))
                return "/goal · новый ход начат";
        }
        return "/goal · в очереди, начало хода не подтверждено";
    }
    public async Task Poll(Profile p, bool verify = false)
    {
        var id = p.Id;
        var home = p.Key;
        long now = Now;
        var since = Math.Max(Data.Since, now - 8 * 86400);
        void Show(string text, int pending = 0)
        {
            lock (Sync)
                Views[id] = new(id, text, quotas.GetValueOrDefault(home, "—"), pending, DateTime.Now.ToString("HH:mm:ss"));
        }
        List<Failure> items;
        lock (Sync)
        {
            if (Running(id) is string running)
            {
                Show("В фоне · " + running[..8]);
                return;
            }
            if (Off(id))
            {
                Show("Пауза");
                return;
            }
        }
        var latest = p.Failures(since);
        lock (Sync)
        {
            items = [];
            bool changed = false;
            foreach (var f in latest)
            {
                var key = Key(p, f);
                if (Data.Handled.ContainsKey(key))
                    continue;
                if (Data.GoalStops.TryGetValue(key, out var expected))
                {
                    // A replacement, removal, manual stop or edit permanently closes this attempt.
                    if (f.Goal == null || !f.IsGoal || expected != f.Goal.Id + "/" + f.Goal.Updated)
                    {
                        Data.Handled[key] = 0;
                        changed = true;
                        continue;
                    }
                }
                else if (f.Goal != null && (f.Goal.Status != "complete" || f.Goal.Updated / 1000 >= f.At))
                {
                    Data.GoalStops[key] = f.Goal.Id + "/" + f.Goal.Updated;
                    changed = true;
                }
                if (f.Eligible(Data.GoalsSince))
                    items.Add(f);
            }
            if (changed)
                Save();
        }
        var count = items.Count;
        if (count == 0 && !verify)
        {
            retry.Remove(home);
            Show("Наблюдение");
            return;
        }
        var due = retry.GetValueOrDefault(home);
        if (count > 0 && now < due && !verify)
        {
            string? previous;
            lock (Sync)
                previous = Views.GetValueOrDefault(id)?.Status;
            Show(previous != null && (previous.StartsWith("Откройте") || previous.StartsWith("В очереди")) ? previous : "Проверка " + Stamp(due), count);
            return;
        }
        if (count > 0 && items.All(f => now - f.At < MinimumAge) && !verify)
        {
            Show("Лимит · ожидание", count);
            return;
        }
        if (!verify && count > 0 && !items.Any(f => !p.Queued(f.Thread) && (MayStart(p, f) || p.Loaded(f.Thread))))
        {
            retry[home] = Now + 120;
            Show(p.Queued(items[0].Thread) ? "В очереди есть сообщение" : "Откройте чат " + items[0].Thread[..8], count);
            return;
        }
        Quota q;
        try
        {
            q = await read(p);
            quotas[home] = q.Summary + "  ·  " + DateTime.Now.ToString("HH:mm");
            quotaTimes[home] = Now;
        }
        catch
        {
            retry[home] = Now + 300;
            quotas[home] = "Нет ответа";
            Show("Квота не подтверждена", count);
            return;
        }
        if (!q.Allowed)
            retry[home] = Math.Min(q.Next, Now + 21600);
        else
            retry.Remove(home);
        if (count == 0)
        {
            Show("Наблюдение");
            return;
        }
        if (!q.Allowed)
        {
            Show("Проверка " + Stamp(retry[home]), count);
            return;
        }
        var status = "Наблюдение";
        var keep = count;
        foreach (var f in items)
        {
            if (Now - f.At < MinimumAge)
            {
                status = "Лимит · ожидание";
                continue;
            }
            var key = Key(p, f);
            lock (Sync)
            {
                if (Off(id))
                    return;
                if (Data.Handled.ContainsKey(key))
                {
                    keep--;
                    continue;
                }
                if (q.Owner != f.Owner)
                {
                    Data.Handled[key] = Now;
                    Record(id, "Пропуск · другой аккаунт · " + f.Thread[..8]);
                    keep--;
                    continue;
                }
                if (Data.Handled.Count(x => x.Key.StartsWith(home + "/" + f.Thread + "/") && x.Value > Now - 86400) >= 3)
                {
                    Data.Handled[key] = Now;
                    Record(id, "Пропуск · три попытки за сутки · " + f.Thread[..8]);
                    keep--;
                    continue;
                }
            }
            if (p.Queued(f.Thread))
            {
                status = "В очереди есть сообщение";
                continue;
            }
            bool background = !p.Loaded(f.Thread);
            if (background && !MayStart(p, f))
            {
                status = "Откройте чат " + f.Thread[..8];
                continue;
            }
            if (Now - quotaTimes[home] > 120)
            {
                status = "Повторная проверка";
                break;
            }
            if (!p.Failures(since).Contains(f) || p.Queued(f.Thread))
            {
                keep--;
                continue;
            }
            Task<bool>? delivery = null;
            try
            {
                lock (Sync)
                {
                    if (Off(id))
                        return;
                    if (Data.Handled.ContainsKey(key))
                    {
                        keep--;
                        continue;
                    }
                    if (!f.Eligible(Data.GoalsSince))
                    {
                        keep--;
                        continue;
                    }
                    if (background)
                    {
                        if (!MayStart(p, f))
                            return;
                        Data.Handled[key] = Now;
                        Record(id, "Запуск в фоне · " + f.Thread[..8]);
                        Launch(p, f);
                        Show("В фоне · " + f.Thread[..8], keep - 1);
                        return;
                    }
                    Data.Handled[key] = Now;
                    // Commit before dispatch. Never replay after an uncertain CLI exit or process crash.
                    Record(id, (f.IsGoal ? "Попытка /goal · " : "Попытка · ") + f.Thread[..8]);
                    if (!f.IsGoal)
                        delivery = send(p, f);
                }
                if (f.IsGoal)
                {
                    var result = await ResumeGoal(p, f) + " · " + f.Thread[..8];
                    lock (Sync)
                        Record(id, result);
                    Notify?.Invoke(id, result);
                    keep--;
                    continue;
                }
                if (delivery == null || !await delivery)
                    throw new IOException();
                lock (Sync)
                    Record(id, "Codex принял сообщение · " + f.Thread[..8]);
                Notify?.Invoke(id, "Продолжение в очереди Codex · " + f.Thread[..8]);
            }
            catch
            {
                lock (Sync)
                    Record(id, "Доставка не подтверждена · " + f.Thread[..8] + " · без повтора");
                Notify?.Invoke(id, "Проверьте чат " + f.Thread[..8] + ". Доставка не подтверждена.");
            }
            keep--;
        }
        if (keep > 0)
            retry[home] = Now + 120;
        Show(status, keep);
    }
}
