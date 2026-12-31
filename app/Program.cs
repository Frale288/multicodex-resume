using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

static class Program
{
    public static string Folder => Path.Combine(Profile.Local, "MultiCodexResume", "data");
    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\MultiCodexResume_v1_" + Environment.UserName, out bool first);
        using var open = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MultiCodexResumeShow_v1_" + Environment.UserName);
        if (!first)
        {
            if (!args.Contains("--tray"))
                open.Set();
            return;
        }
        ApplicationConfiguration.Initialize();
        try
        {
            var engine = new Engine(Folder);
            using var window = new Dashboard(engine, open, args.Contains("--check"));
            if (!args.Contains("--tray"))
                window.Show();
            Application.Run();
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(Folder, "error.txt"), DateTime.Now + " " + ex.GetType().Name + " " + ex.StackTrace);
            if (!args.Contains("--tray"))
                MessageBox.Show("Не удалось запустить наблюдение. Подробности в папке данных.", "MultiCodex Resume");
        }
        GC.KeepAlive(mutex);
    }
}
class Dashboard : Form
{
    readonly Engine engine; readonly EventWaitHandle open;
    readonly NotifyIcon tray = new();
    readonly ManualResetEventSlim wake = new(false);
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly Color ink = Color.FromArgb(27, 44, 60), teal = Color.FromArgb(10, 107, 91), muted = Color.FromArgb(76, 94, 111);
    readonly DataGridView grid = new(); readonly ListBox history = new();
    readonly Label info = new(); readonly Button pause = new(), disable = new(), cancel = new(), refresh = new();
    readonly CheckBox startup = new();
    readonly ToolStripMenuItem pauseItem = new();
    volatile bool verify; bool ending; long lastCheck; string lastLog = ""; string message = "";
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    static Icon MakeIcon()
    {
        using var b = new Bitmap(48, 48);
        using var g = Graphics.FromImage(b);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var bg = new SolidBrush(Color.FromArgb(14, 126, 106));
        g.FillEllipse(bg, 1, 1, 46, 46);
        g.FillPolygon(Brushes.White, new Point[] { new(17, 12), new(36, 24), new(17, 36) });
        var h = b.GetHicon();
        var i = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        return i;
    }
    public Dashboard(Engine e, EventWaitHandle ev, bool check)
    {
        verify = check;
        engine = e;
        open = ev;
        Text = "MultiCodex Resume 1.2.0";
        Icon = MakeIcon();
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(244, 247, 249);
        ForeColor = ink;
        ClientSize = new(880, 708);
        MinimumSize = new(826, 650);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(24, 17, 24, 14), ColumnCount = 1, RowCount = 9 };
        foreach (int n in new[] { 38, 34, -68, 50, 32, -32, 36, 36, 38 })
            root.RowStyles.Add(new RowStyle(n < 0 ? SizeType.Percent : SizeType.Absolute, Math.Abs(n)));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(root);
        Label Title(string s, float size) => new()
        {
            Text = s,
            Font = new Font("Segoe UI", size, FontStyle.Bold),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        root.Controls.Add(Title("MultiCodex Resume", 18), 0, 0);
        info.Dock = DockStyle.Fill;
        info.ForeColor = teal;
        root.Controls.Add(info, 0, 1);
        grid.Dock = DockStyle.Fill;
        grid.BorderStyle = BorderStyle.None;
        grid.BackgroundColor = Color.White;
        grid.RowHeadersVisible = false;
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.AllowUserToResizeColumns = false;
        grid.MultiSelect = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.GridColor = BackColor;
        grid.RowTemplate.Height = 32;
        grid.ColumnHeadersHeight = 34;
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersDefaultCellStyle = new()
        {
            BackColor = Color.FromArgb(227, 235, 239),
            ForeColor = ink,
            Font = new Font("Segoe UI", 9, FontStyle.Bold),
            Padding = new(5, 0, 0, 0)
        };
        grid.DefaultCellStyle = new()
        {
            Padding = new(5, 0, 0, 0),
            SelectionBackColor = Color.FromArgb(211, 240, 233),
            SelectionForeColor = ink,
            ForeColor = ink
        };
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        foreach (var (s, w) in new[] { ("Профиль", 14), ("Состояние", 30), ("Ожидают", 13), ("Остаток 5 ч / нед.  ·  время", 28), ("Проверка", 15) })
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = s, FillWeight = w, SortMode = DataGridViewColumnSortMode.NotSortable });
        grid.SelectionChanged += (_, _) => Buttons();
        root.Controls.Add(grid, 0, 2);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(0, 5, 0, 0) };
        void Add(Button b, string s, int w, Action act)
        {
            b.Text = s;
            b.Width = w;
            b.Height = 34;
            b.Margin = new Padding(0, 2, 8, 0);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = b == refresh ? teal : Color.FromArgb(224, 233, 238);
            b.ForeColor = b == refresh ? Color.White : ink;
            b.Click += (_, _) => { try { act(); } catch { MessageBox.Show("Действие не выполнено. Проверьте доступ к данным профиля."); } };
            actions.Controls.Add(b);
        }
        Add(refresh, "Обновить квоты", 162, () => { verify = true; wake.Set(); });
        Add(pause, "Пауза для всех", 170, () => Toggle(0));
        Add(disable, "Пауза профиля", 189, () => { if (Selected > 0) Toggle(Selected); });
        Add(cancel, "Отменить ожидания", 192, () =>
        {
            var id = Selected;
            if (id > 0 && engine.Running(id) != null)
            {
                if (MessageBox.Show($"Прервать фоновую работу в профиле № {id}?", "MultiCodex Resume", MessageBoxButtons.YesNo) == DialogResult.Yes)
                    engine.StopJob(id);
                return;
            }
            if (id > 0 && MessageBox.Show($"Отменить все ожидающие продолжения профиля № {id}?", "MultiCodex Resume", MessageBoxButtons.YesNo) == DialogResult.Yes)
            {
                engine.Skip(id);
                wake.Set();
            }
        });
        root.Controls.Add(actions, 0, 3);
        root.Controls.Add(Title("Журнал событий", 11), 0, 4);
        history.BorderStyle = BorderStyle.None;
        history.Dock = DockStyle.Fill;
        history.IntegralHeight = false;
        history.ForeColor = muted;
        history.Font = new Font("Segoe UI", 10);
        root.Controls.Add(history, 0, 5);
        var goals = new CheckBox
        {
            Name = "ResumeGoals",
            Text = "Возобновлять /goal после сброса лимита",
            AutoSize = true,
            Checked = engine.Data.GoalsSince.HasValue,
            Margin = new Padding(3, 8, 10, 0)
        };
        var goalLine = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        goalLine.Controls.Add(goals);
        goalLine.Controls.Add(new Label
        {
            Text = "Только новые остановки во всех профилях",
            AutoSize = true,
            ForeColor = muted,
            Margin = new Padding(10, 9, 0, 0)
        });
        root.Controls.Add(goalLine, 0, 6);
        goals.CheckedChanged += (_, _) =>
        {
            try
            {
                engine.SetGoals(goals.Checked);
                wake.Set();
                UpdateScreen();
            }
            catch { MessageBox.Show("Не удалось сохранить настройку /goal. Проверьте папку данных."); }
        };
        var background = new CheckBox
        {
            Name = "ResumeUnloaded",
            Text = "Продолжать в фоне, даже если чат закрыт",
            AutoSize = true,
            Checked = engine.Data.BackgroundSince.HasValue,
            Margin = new Padding(3, 8, 10, 0)
        };
        var backgroundLine = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        backgroundLine.Controls.Add(background);
        backgroundLine.Controls.Add(new Label { Text = "Для новых остановок · Codex можно закрыть", AutoSize = true, ForeColor = muted, Margin = new Padding(10, 9, 0, 0) });
        root.Controls.Add(backgroundLine, 0, 7);
        background.CheckedChanged += (_, _) =>
        {
            try
            {
                engine.SetBackground(background.Checked);
                wake.Set();
                UpdateScreen();
            }
            catch { MessageBox.Show("Не удалось сохранить настройку фонового режима."); }
        };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new(0, 6, 0, 0) };
        startup.Text = "Запускать при входе в Windows";
        startup.AutoSize = true;
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            startup.Checked = key?.GetValue("MultiCodexResume") != null;
        startup.CheckedChanged += (_, _) =>
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (startup.Checked)
                key.SetValue("MultiCodexResume", "\"" + Application.ExecutablePath + "\" --tray");
            else
                key.DeleteValue("MultiCodexResume", false);
        };
        bottom.Controls.Add(startup);
        bottom.Controls.Add(new Label { Text = "Закрытие окна сворачивает программу в трей.", AutoSize = true, Margin = new(34, 4, 0, 0), ForeColor = muted });
        root.Controls.Add(bottom, 0, 8);
        tray.Icon = Icon;
        tray.Text = Text;
        tray.Visible = true;
        tray.DoubleClick += (_, _) => Reveal();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => Reveal());
        pauseItem.Click += (_, _) => Toggle(0);
        menu.Items.Add(pauseItem);
        menu.Items.Add("Выход", null, (_, _) => End());
        tray.ContextMenuStrip = menu;
        FormClosing += (_, ev) => { if (!ending && ev.CloseReason == CloseReason.UserClosing) { ev.Cancel = true; Hide(); } else End(); };
        var handle = Handle;
        engine.Notify = (id, msg) => { if (!ending) BeginInvoke(() => tray.ShowBalloonTip(4500, "MultiCodex · " + id, msg, ToolTipIcon.Info)); };
        timer.Tick += (_, _) => { if (open.WaitOne(0)) Reveal(); UpdateScreen(); };
        timer.Start();
        UpdateScreen();
        Task.Run(Loop);
    }
    int Selected => grid.SelectedRows.Count > 0 && grid.SelectedRows[0].Tag is int i ? i : 0;
    void Buttons()
    {
        int id = Selected;
        lock (engine.Sync)
        {
            pause.Text = engine.Data.Paused ? "Запустить все" : "Пауза для всех";
            pauseItem.Text = pause.Text;
            disable.Enabled = id > 0 && !engine.Data.Paused;
            disable.Text = engine.Data.Disabled.Contains(id) ? "Включить профиль" : "Пауза профиля";
            bool running = id > 0 && engine.Running(id) != null;
            cancel.Text = running ? "Остановить фон" : "Отменить ожидания";
            cancel.Enabled = running || (id > 0 && engine.Views.GetValueOrDefault(id)?.Pending > 0);
        }
    }
    void Toggle(int id)
    {
        engine.Toggle(id);
        wake.Set();
        UpdateScreen();
    }
    void Reveal()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        UpdateScreen();
    }
    void End()
    {
        if (ending)
            return;
        ending = true;
        var activeJobs = engine.StopAll();
        wake.Set();
        timer.Stop();
        tray.Visible = false;
        tray.Dispose();
        try
        {
            Task.WaitAll(activeJobs, TimeSpan.FromSeconds(4));
        }
        catch (AggregateException) { }
        Application.ExitThread();
    }
    void UpdateScreen()
    {
        lock (engine.Sync)
        {
            var rows = engine.Views.Values.OrderBy(x => x.Id).ToArray();
            int total = rows.Sum(r => r.Pending);
            var title = engine.Data.Paused ? "Пауза" : $"Профилей  {rows.Length}     •     Включено  {rows.Count(v => !engine.Off(v.Id))}     •     Ожидают  {total}";
            info.Text = title + "     •     " + message;
            tray.Text = "MultiCodex Resume · " + (engine.Data.Paused ? "Пауза" : $"Ожидают {total}");
            for (int i = 0; i < rows.Length; i++)
            {
                var v = rows[i];
                if (i >= grid.Rows.Count)
                    grid.Rows.Add();
                var row = grid.Rows[i];
                row.Tag = v.Id;
                string[] values = ["№ " + v.Id, engine.Running(v.Id) is string current ? "В фоне · " + current[..8] : engine.Off(v.Id) ? "Пауза" : v.Status, v.Pending.ToString(), v.Quota, v.Checked];
                for (int k = 0; k < values.Length; k++)
                    if (!Equals(row.Cells[k].Value, values[k]))
                        row.Cells[k].Value = values[k];
                row.Cells[1].Style.ForeColor = engine.Off(v.Id) ? muted : v.Status == "Наблюдение" ? teal : Color.DarkGoldenrod;
            }
            while (grid.Rows.Count > rows.Length)
                grid.Rows.RemoveAt(grid.Rows.Count - 1);
            var log = string.Join("\n", engine.Data.History.Select(n => $"  {Engine.Stamp(n.At)}     {(n.Profile == 0 ? "Все" : "№ " + n.Profile)}     {n.Text}"));
            if (log != lastLog || history.Items.Count == 0)
            {
                history.Items.Clear();
                lastLog = log;
                if (log == "")
                    history.Items.Add("  Ожидаю новые остановки из-за лимита с " + Engine.Stamp(engine.Data.Since) + ".");
                else
                    history.Items.AddRange(log.Split('\n'));
            }
            Buttons();
        }
    }
    async Task Loop()
    {
        while (!engine.Exit)
        {
            var force = verify;
            verify = false;
            wake.Reset();
            try
            {
                var profiles = Profile.All();
                lock (engine.Sync)
                {
                    message = force ? "Проверяю квоты…" : "Сканирование…";
                    foreach (var id in engine.Views.Keys.Except(profiles.Select(x => x.Id)).ToArray())
                        engine.Views.Remove(id);
                }
                foreach (var p in profiles)
                {
                    if (engine.Exit)
                        return;
                    try
                    {
                        await engine.Poll(p, force);
                    }
                    catch (Exception ex) { engine.Error(p.Id, "Ошибка чтения · " + ex.GetType().Name.Replace("Exception", "")); }
                }
                lock (engine.Sync)
                {
                    lastCheck = Engine.Now;
                    message = "Проверено в " + DateTime.Now.ToString("HH:mm:ss");
                    var file = Path.Combine(Program.Folder, "monitor.json");
                    File.WriteAllText(file + ".new", JsonSerializer.Serialize(new
                    {
                        lastCheck,
                        version = Application.ProductVersion,
                        backgroundEnabled = engine.Data.BackgroundSince.HasValue,
                        goalsEnabled = engine.Data.GoalsSince.HasValue,
                        pause = engine.Data.Paused,
                        profiles = engine.Views.Values.ToArray()
                    }));
                    File.Move(file + ".new", file, true);
                }
            }
            catch { lock (engine.Sync) message = "Ошибка доступа к настройкам или данным"; }
            if (!verify)
                wake.Wait(TimeSpan.FromSeconds(30));
        }
    }
}
