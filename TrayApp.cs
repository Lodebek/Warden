using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Reflection;
using Microsoft.Win32;

namespace Warden;

sealed class TrayApp : ApplicationContext
{
    public static readonly string ExitSignalName = @"Local\Warden.Exit" + Paths.Suffix;
    static readonly TimeSpan AlertCooldown = TimeSpan.FromMinutes(30);
    // After sign-in, apps that start by themselves get this long before Warden reopens what is still missing.
    static readonly TimeSpan ReopenDelay = TimeSpan.FromSeconds(25);

    readonly EventWaitHandle _exitSignal = new(false, EventResetMode.AutoReset, ExitSignalName);
    readonly NotifyIcon _tray;
    readonly SystemMonitor _monitor = new();
    readonly Control _ui = new();                       // marshals monitor events onto the UI thread
    readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 60_000 };
    readonly Dictionary<string, Issue> _active = new();  // ongoing conditions, by key
    readonly List<Issue> _recent = new();                // newest first
    readonly Dictionary<string, DateTime> _lastAlerted = new();
    readonly Icon _green = Dot(Color.FromArgb(46, 160, 67));
    readonly Icon _amber = Dot(Color.FromArgb(219, 154, 4));
    readonly Icon _red = Dot(Color.FromArgb(218, 54, 51));
    readonly Settings _settings = Settings.Load();
    readonly SessionKeeper _keeper;
    bool _reopening;
    Issue? _balloonIssue;
    DateTime _snoozedUntil = DateTime.MinValue;

    public TrayApp()
    {
        _ = _ui.Handle;
        _tray = new NotifyIcon { Icon = _green, Text = "Warden: all quiet", Visible = true };
        _tray.ContextMenuStrip = BuildMenu();
        _tray.BalloonTipClicked += (_, _) => { if (_balloonIssue is { } i) ClaudeHandoff.Open(i); };
        _tray.BalloonTipClosed += (_, _) => _balloonIssue = null;
        _tray.MouseUp += (_, e) =>
        {
            // Left-click opens the same menu as right-click.
            if (e.Button == MouseButtons.Left)
                typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.Invoke(_tray, null);
        };

        _monitor.Raised += (issue, ongoing) => OnUi(() => OnRaised(issue, ongoing));
        _monitor.Cleared += key => OnUi(() => OnCleared(key));
        _monitor.Start();

        _statusTimer.Tick += (_, _) => UpdateStatus();
        _statusTimer.Start();

        ThreadPool.RegisterWaitForSingleObject(_exitSignal, (_, _) => OnUi(ExitThread), null, Timeout.Infinite, true);

        _keeper = new SessionKeeper(_settings);
        SystemEvents.SessionEnding += OnSessionEnding;

        if (!Paths.IsTrialCopy) Startup.Refresh();
        Log.Write("Warden started");

        if (_settings.ReopenAfterRestart && _keeper.Pending is { } before)
        {
            Log.Write($"Found the list of {before.Apps.Count} apps open before the restart ({before.Taken:yyyy-MM-dd HH:mm})");
            var wait = new System.Windows.Forms.Timer { Interval = (int)ReopenDelay.TotalMilliseconds };
            wait.Tick += async (_, _) =>
            {
                wait.Stop();
                wait.Dispose();
                if (_settings.ReopenAfterRestart) await ReopenAsync(before);
            };
            wait.Start();
        }
    }

    void OnSessionEnding(object? sender, SessionEndingEventArgs e) => _keeper.SessionEnding();

    /// <summary>Opens again whatever the list names and is not open now, then says what it did.</summary>
    async Task ReopenAsync(SessionSnapshot list)
    {
        if (_reopening) return;
        _reopening = true;
        try
        {
            var result = await Task.Run(() => Session.Reopen(list, _settings, planOnly: false));
            _keeper.MarkReopened();
            foreach (var line in result.Lines()) Log.Write("Reopen " + line);

            string message = result.Opened.Count == 0
                ? "Everything from before the restart is already open."
                : "Reopened " + string.Join(", ", result.Opened) + ".";
            if (result.Notes.Count > 0) message += " " + result.Notes[0];
            if (message.Length > 250) message = message[..247] + "...";
            _balloonIssue = null;
            if (!_ui.IsDisposed)
                _tray.ShowBalloonTip(10_000, "Warden", message, result.Notes.Count > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        catch (Exception ex) { Log.Write($"Reopen failed: {ex.Message}"); }
        finally { _reopening = false; }
    }

    void OnUi(Action action)
    {
        try { if (!_ui.IsDisposed) _ui.BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    void OnRaised(Issue issue, bool ongoing)
    {
        if (ongoing)
        {
            if (_active.ContainsKey(issue.Key)) return;   // already known
            _active[issue.Key] = issue;
        }
        _recent.Insert(0, issue);
        if (_recent.Count > 20) _recent.RemoveAt(_recent.Count - 1);
        Log.Write($"ALERT {issue.Title} | {issue.Details.ReplaceLineEndings(" ")}");

        var now = DateTime.Now;
        bool coolingDown = _lastAlerted.TryGetValue(issue.Key, out var last) && now - last < AlertCooldown;
        if (!coolingDown && now >= _snoozedUntil)
        {
            _lastAlerted[issue.Key] = now;
            _balloonIssue = issue;
            _tray.ShowBalloonTip(15_000, issue.Title, "Click here and Claude will take a look.",
                issue.Severity == Severity.Problem ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        UpdateStatus();
    }

    void OnCleared(string key)
    {
        if (!_active.Remove(key, out var issue)) return;
        Log.Write($"RESOLVED {issue.Title}");
        UpdateStatus();
    }

    void UpdateStatus()
    {
        int lastHour = _recent.Count(i => DateTime.Now - i.When < TimeSpan.FromHours(1));
        (Icon icon, string text) = _active.Count > 0
            ? (_red, $"Warden: {_active.Count} problem{(_active.Count == 1 ? "" : "s")} right now")
            : lastHour > 0
                ? (_amber, $"Warden: {lastHour} alert{(lastHour == 1 ? "" : "s")} in the last hour")
                : (_green, "Warden: all quiet");
        if (DateTime.Now < _snoozedUntil) text += $" (snoozed till {_snoozedUntil:HH:mm})";
        _tray.Icon = icon;
        _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        var status = new ToolStripMenuItem("Warden") { Enabled = false };
        var ask = new ToolStripMenuItem("Ask Claude about this PC...", null, (_, _) => ClaudeHandoff.Open(null));
        ask.Font = new Font(ask.Font, FontStyle.Bold);
        var current = new ToolStripMenuItem("Problems right now");
        var recent = new ToolStripMenuItem("Recent alerts");
        var fixAudio = new ToolStripMenuItem("Fix audio (restart audio services)", null,
            async (_, _) => await RunFixAsync("Audio services", QuickFixes.RestartAudio));
        var fixPrint = new ToolStripMenuItem("Fix printing (restart print spooler)", null,
            async (_, _) => await RunFixAsync("Print spooler", QuickFixes.RestartSpooler));
        var snooze = new ToolStripMenuItem("Snooze alerts for 1 hour", null, (_, _) =>
        {
            _snoozedUntil = DateTime.Now < _snoozedUntil ? DateTime.MinValue : DateTime.Now.AddHours(1);
            UpdateStatus();
        });
        var reopen = new ToolStripMenuItem("Reopen my apps after a restart", null, (_, _) =>
        {
            _settings.ReopenAfterRestart = !_settings.ReopenAfterRestart;
            _settings.Save();
        });
        var reopenNow = new ToolStripMenuItem("Reopen what was open before the last restart", null, async (_, _) =>
        {
            if (Session.Load(SessionKeeper.BeforeFile) is { } list) await ReopenAsync(list);
        });
        var startup = new ToolStripMenuItem("Start with Windows", null, (_, _) => Startup.Set(!Startup.IsEnabled));
        var folder = new ToolStripMenuItem("Open Warden folder", null,
            (_, _) => Process.Start("explorer.exe", Paths.Root)?.Dispose());
        var exit = new ToolStripMenuItem("Exit", null, (_, _) => ExitThread());

        menu.Items.AddRange(new ToolStripItem[]
        {
            status, new ToolStripSeparator(), ask, current, recent, new ToolStripSeparator(),
            fixAudio, fixPrint, new ToolStripSeparator(), reopen, reopenNow, new ToolStripSeparator(),
            snooze, startup, folder, exit,
        });

        menu.Opening += (_, _) =>
        {
            status.Text = _tray.Text;
            Fill(current, _active.Values.OrderByDescending(i => i.When), "Nothing wrong right now");
            Fill(recent, _recent, "No alerts yet");
            snooze.Checked = DateTime.Now < _snoozedUntil;
            startup.Checked = Startup.IsEnabled;
            reopen.Checked = _settings.ReopenAfterRestart;
            reopenNow.Enabled = !_reopening && File.Exists(SessionKeeper.BeforeFile);
        };
        return menu;
    }

    static void Fill(ToolStripMenuItem parent, IEnumerable<Issue> issues, string emptyText)
    {
        foreach (var old in parent.DropDownItems.Cast<ToolStripItem>().ToList()) old.Dispose();
        foreach (var issue in issues)
        {
            var title = issue.Title.Length > 70 ? issue.Title[..70] + "..." : issue.Title;
            parent.DropDownItems.Add(new ToolStripMenuItem($"{issue.When:HH:mm}  {title}", null,
                (_, _) => ClaudeHandoff.Open(issue)) { ToolTipText = "Open Claude on this" });
        }
        if (parent.DropDownItems.Count == 0)
            parent.DropDownItems.Add(new ToolStripMenuItem(emptyText) { Enabled = false });
    }

    async Task RunFixAsync(string what, string script)
    {
        Log.Write($"Quick fix requested: {what}");
        bool? ok = await QuickFixes.RunElevatedAsync(script);
        string message = ok switch
        {
            true => $"{what} restarted.",
            false => $"{what} did not come back up. Try \"Ask Claude about this PC\".",
            null => "Cancelled: admin permission was declined.",
        };
        Log.Write($"Quick fix {what}: {message}");
        _balloonIssue = null;
        _tray.ShowBalloonTip(5_000, "Warden", message, ok == true ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    protected override void ExitThreadCore()
    {
        _statusTimer.Stop();
        SystemEvents.SessionEnding -= OnSessionEnding;
        _keeper.Dispose();
        _monitor.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _ui.Dispose();
        Log.Write("Warden stopped");
        base.ExitThreadCore();
    }

    static Icon Dot(Color color)
    {
        int size = SystemInformation.SmallIconSize.Width;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(1, 1, size - 3, size - 3);
            using var fill = new SolidBrush(color);
            using var ring = new Pen(Color.FromArgb(230, Color.White), Math.Max(1f, size / 12f));
            g.FillEllipse(fill, r);
            g.DrawEllipse(ring, r);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
