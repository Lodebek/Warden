using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Drawing.Printing;
using System.ServiceProcess;

namespace Warden;

/// <summary>
/// Cheap local checks. Nothing here talks to Claude; it only raises issues.
/// "Ongoing" issues (hung spooler, stopped service, frozen window, full disk) stay active
/// until their condition clears. Event-log issues are one-shot.
/// </summary>
sealed class SystemMonitor : IDisposable
{
    public event Action<Issue, bool>? Raised;   // (issue, ongoing)
    public event Action<string>? Cleared;       // issue key

    public static readonly string[] WatchedServices = { "Audiosrv", "AudioEndpointBuilder", "Spooler" };
    public static readonly string[] WatchedLogs = { "System", "Application", "Microsoft-Windows-PrintService/Admin" };

    static readonly TimeSpan PrinterProbeTimeout = TimeSpan.FromSeconds(20);
    static readonly TimeSpan HungThreshold = TimeSpan.FromSeconds(30);

    readonly CancellationTokenSource _cts = new();
    readonly List<EventLogWatcher> _watchers = new();
    readonly Dictionary<int, DateTime> _hungSince = new();
    readonly HashSet<int> _hungRaised = new();
    readonly Dictionary<string, int> _serviceBadCount = new();
    Task? _printerProbe;
    DateTime _printerProbeStarted;
    DateTime _lastDiskCheck = DateTime.MinValue;

    public void Start()
    {
        StartEventWatchers();
        _ = Task.Run(() => LoopAsync(TimeSpan.FromSeconds(15), PollFast));
        // The printer probe can block for its whole timeout, so it gets its own loop.
        _ = Task.Run(() => LoopAsync(TimeSpan.FromSeconds(30), CheckPrinting));
    }

    async Task LoopAsync(TimeSpan every, Action check)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token); } catch (TaskCanceledException) { return; }
        while (!_cts.IsCancellationRequested)
        {
            try { check(); }
            catch (Exception ex) { Log.Write($"{check.Method.Name} failed: {ex.Message}"); }
            try { await Task.Delay(every, _cts.Token); } catch (TaskCanceledException) { return; }
        }
    }

    void PollFast()
    {
        CheckServices();
        CheckHungWindows();
        if (DateTime.Now - _lastDiskCheck > TimeSpan.FromMinutes(10))
        {
            _lastDiskCheck = DateTime.Now;
            CheckDisks();
        }
    }

    // ---- Printing: ask the spooler for the printer list, the same call that freezes Ctrl+P dialogs ----

    void CheckPrinting()
    {
        if (_printerProbe is { IsCompleted: false })
        {
            // A previous probe is still stuck. Don't pile up more; just report how long.
            var stuck = DateTime.Now - _printerProbeStarted;
            if (stuck > PrinterProbeTimeout) RaiseSpoolerHung(stuck);
            return;
        }

        _printerProbeStarted = DateTime.Now;
        _printerProbe = Task.Run(() =>
        {
            _ = PrinterSettings.InstalledPrinters.Count;
            _ = new PrinterSettings().PrinterName; // the default printer
        });

        if (((IAsyncResult)_printerProbe).AsyncWaitHandle.WaitOne(PrinterProbeTimeout))
            Cleared?.Invoke("spooler-hung");
        else
            RaiseSpoolerHung(DateTime.Now - _printerProbeStarted);
    }

    void RaiseSpoolerHung(TimeSpan stuck) => Raised?.Invoke(new Issue
    {
        Key = "spooler-hung",
        Severity = Severity.Problem,
        Title = "Printing is stuck: the print spooler is not responding",
        Details = $"Warden asked Windows for the printer list {(int)stuck.TotalSeconds} seconds ago and it has not answered. " +
                  "Any app that opens a print dialog (Ctrl+P) or looks up the default printer will freeze until the " +
                  "Spooler service is restarted. The usual fix: stop Spooler, kill spoolsv.exe if it will not stop, start Spooler (needs admin).",
    }, true);

    // ---- Services that matter for audio and printing ----

    void CheckServices()
    {
        foreach (var name in WatchedServices)
        {
            try
            {
                using var sc = new ServiceController(name);
                var key = $"service:{name}";
                if (sc.StartType == ServiceStartMode.Automatic && sc.Status != ServiceControllerStatus.Running)
                {
                    // Two readings in a row, so a restart in progress doesn't trigger an alert.
                    int bad = _serviceBadCount[name] = _serviceBadCount.GetValueOrDefault(name) + 1;
                    if (bad < 2) continue;
                    Raised?.Invoke(new Issue
                    {
                        Key = key,
                        Severity = Severity.Problem,
                        Title = $"{sc.DisplayName} service is {sc.Status}",
                        Details = $"The {sc.DisplayName} ({name}) service is set to start automatically but its status is {sc.Status}.",
                    }, true);
                }
                else
                {
                    _serviceBadCount[name] = 0;
                    Cleared?.Invoke(key);
                }
            }
            catch (InvalidOperationException) { /* service not installed */ }
        }
    }

    // ---- Frozen windows ----

    void CheckHungWindows()
    {
        var now = DateTime.Now;
        var hung = Native.FindHungWindows().ToDictionary(w => w.Pid, w => w.Title);

        foreach (var pid in _hungSince.Keys.Where(p => !hung.ContainsKey(p)).ToList())
        {
            _hungSince.Remove(pid);
            if (_hungRaised.Remove(pid)) Cleared?.Invoke($"hung:{pid}");
        }

        foreach (var (pid, title) in hung)
        {
            if (!_hungSince.TryGetValue(pid, out var since)) { _hungSince[pid] = now; continue; }
            if (now - since < HungThreshold || !_hungRaised.Add(pid)) continue;

            string name = "unknown", memory = "?";
            try
            {
                using var p = Process.GetProcessById(pid);
                name = p.ProcessName;
                memory = $"{p.WorkingSet64 / 1048576} MB";
            }
            catch { }

            Raised?.Invoke(new Issue
            {
                Key = $"hung:{pid}",
                Severity = Severity.Problem,
                Title = $"{name} is not responding",
                Details = $"The window \"{title}\" ({name}.exe, PID {pid}, {memory} in memory) has not responded for " +
                          $"more than {(int)(now - since).TotalSeconds} seconds. It may hold unsaved work.",
            }, true);
        }
    }

    // ---- Disk space ----

    void CheckDisks()
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            double freeGb = d.AvailableFreeSpace / 1e9, totalGb = d.TotalSize / 1e9;
            double pct = 100.0 * d.AvailableFreeSpace / d.TotalSize;
            bool isSystem = d.Name.Equals(systemRoot, StringComparison.OrdinalIgnoreCase);
            bool low = isSystem ? freeGb < 15 || pct < 5 : freeGb < 3;
            var key = $"disk:{d.Name}";

            if (!low) { Cleared?.Invoke(key); continue; }
            Raised?.Invoke(new Issue
            {
                Key = key,
                Severity = Severity.Warning,
                Title = $"Drive {d.Name.TrimEnd('\\')} is almost full",
                Details = $"{freeGb:0.0} GB free of {totalGb:0} GB ({pct:0.0}%)." +
                          (isSystem ? " Windows gets unstable when the system drive runs out of space." : ""),
            }, true);
        }
    }

    // ---- Event logs: only the errors worth interrupting you for ----

    void StartEventWatchers()
    {
        foreach (var log in WatchedLogs)
        {
            try
            {
                var query = new EventLogQuery(log, PathType.LogName, "*[System[(Level=1 or Level=2)]]");
                var watcher = new EventLogWatcher(query);
                watcher.EventRecordWritten += (_, e) =>
                {
                    if (e.EventRecord is not { } record) return;
                    using (record)
                    {
                        try { OnEvent(log, record); }
                        catch (Exception ex) { Log.Write($"Event handling failed: {ex.Message}"); }
                    }
                };
                watcher.Enabled = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) { Log.Write($"Cannot watch the {log} log: {ex.Message}"); }
        }
    }

    void OnEvent(string log, EventRecord r)
    {
        string provider = r.ProviderName ?? "";
        int id = r.Id;
        string Arg(int i) => r.Properties.Count > i ? r.Properties[i].Value?.ToString() ?? "" : "";

        (string Key, string Title)? hit = provider switch
        {
            "Service Control Manager" when id is 7031 or 7034 => ($"svc-crash:{Arg(0)}", $"Service crashed: {Arg(0)}"),
            // 7011/7009: a service stopped answering the Service Control Manager (how a wedged spooler usually shows up).
            "Service Control Manager" when id is 7011 or 7009 => ($"svc-hang:{Arg(1)}", $"Service not responding: {Arg(1)}"),
            "Service Control Manager" when id == 7022 => ($"svc-hang:{Arg(0)}", $"Service hung while starting: {Arg(0)}"),
            "Application Error" when id == 1000 => ($"app-crash:{Arg(0)}", $"{Arg(0)} crashed"),
            "Application Hang" when id == 1002 => ($"app-hang:{Arg(0)}", $"{Arg(0)} hung and was closed"),
            "Microsoft-Windows-Kernel-Power" when id == 41 => ("kernel-power", "Windows restarted without shutting down cleanly"),
            "Microsoft-Windows-WHEA-Logger" => ($"whea:{id}", "Hardware error reported (WHEA)"),
            "BugCheck" when id == 1001 => ("bugcheck", "Windows recovered from a crash (blue screen)"),
            "Display" when id == 4101 => ("gpu-reset", "Graphics driver stopped responding and recovered"),
            "nvlddmkm" => ("gpu-reset", "NVIDIA graphics driver error"),
            "disk" or "Ntfs" or "volmgr" or "stornvme" or "storahci" or "iaStorAC" or "iaStorVD"
                => ($"storage:{provider}:{id}", $"Storage error reported by {provider}"),
            _ when log.StartsWith("Microsoft-Windows-PrintService") => ($"print:{id}", "Printing error"),
            _ when provider.Contains("Audio", StringComparison.OrdinalIgnoreCase) => ($"audio:{id}", "Audio error"),
            _ => null,
        };
        if (hit is null) return;

        string message = Describe(r);
        if (message.Length > 1500) message = message[..1500] + "...";

        Raised?.Invoke(new Issue
        {
            Key = "evt:" + hit.Value.Key,
            Severity = Severity.Problem,
            Title = hit.Value.Title,
            Details = $"Event log: {log}. Source: {provider}. Event ID: {id}. Time: {r.TimeCreated:g}.\n\n{message}",
        }, false);
    }

    /// <summary>
    /// The event's message, or its raw values when Windows can't fill in the message template
    /// (events written by scripts and tests often carry fewer values than the template expects,
    /// which leaves "%2", "%3"... in the text).
    /// </summary>
    internal static string Describe(EventRecord r)
    {
        string message;
        try { message = r.FormatDescription() ?? ""; } catch { message = ""; }
        if (message.Length > 0 && System.Text.RegularExpressions.Regex.Matches(message, @"%\d+").Count < 2) return message;

        var values = r.Properties.Select(p => p.Value?.ToString()?.Trim()).Where(v => !string.IsNullOrEmpty(v)).ToList();
        return values.Count > 0 ? "Event data: " + string.Join(" | ", values) : message;
    }

    public void Dispose()
    {
        _cts.Cancel();
        foreach (var w in _watchers) { try { w.Enabled = false; w.Dispose(); } catch { } }
    }
}
