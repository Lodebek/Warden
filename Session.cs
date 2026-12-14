using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Warden;

// Remembers which apps are open, so that after a restart Warden can open them again.
// Browsers are reopened one profile at a time. Everything else is simply started again: the apps this is for
// (VS Code and its relatives, IDEs) bring back their own windows, on the screens they were on.

sealed class SessionSnapshot
{
    public DateTime Taken { get; set; }
    public DateTime Boot { get; set; }
    /// <summary>Saved because Windows was shutting down, restarting or signing out.</summary>
    public bool Ended { get; set; }
    public DateTime? Reopened { get; set; }
    public List<OpenApp> Apps { get; set; } = new();
}

sealed class OpenApp
{
    public string Name { get; set; } = "";
    public string Exe { get; set; } = "";
    /// <summary>Browsers only, and only when it is not the browser's usual data folder.</summary>
    public string? UserData { get; set; }
    /// <summary>Browsers only: the profiles that had a window open.</summary>
    public List<BrowserProfile>? Profiles { get; set; }
    public List<OpenWindow> Windows { get; set; } = new();
}

sealed class BrowserProfile
{
    public string Dir { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The taskbar identity that profile's windows carry; tells whether it is open already.</summary>
    public string? AppId { get; set; }
}

sealed class OpenWindow
{
    public string Title { get; set; } = "";
    public string? Profile { get; set; }
    public string Screen { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public string State { get; set; } = "normal";
}

sealed class ReopenResult
{
    public List<string> Opened { get; } = new();
    public List<string> Skipped { get; } = new();
    public List<string> Notes { get; } = new();

    public IEnumerable<string> Lines() =>
        Opened.Select(o => "opened: " + o)
            .Concat(Skipped.Select(s => "left alone: " + s))
            .Concat(Notes.Select(n => "note: " + n));
}

static class Session
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Browser exe -> its usual data folder, under %LOCALAPPDATA%.
    static readonly Dictionary<string, string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome.exe"] = @"Google\Chrome\User Data",
        ["msedge.exe"] = @"Microsoft\Edge\User Data",
        ["brave.exe"] = @"BraveSoftware\Brave-Browser\User Data",
    };

    // Helpers that put up a window of their own but mean nothing when started by hand.
    static readonly HashSet<string> Helpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "git-credential-manager.exe", "git-credential-manager-ui.exe", "git-credential-manager-core.exe",
    };

    static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    // How a browser window's taskbar identity reads: "Chrome" for the Default profile, "Chrome.UserData.Profile2"
    // for the folder "Profile 2", and "...SystemProfile" for the profile picker.
    const string UsualDataMarker = ".UserData.";
    const string PickerSuffix = ".SystemProfile";

    public static DateTime BootTime() => DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

    static bool IsBrowser(string exe) => Browsers.ContainsKey(Path.GetFileName(exe));

    static string UsualUserData(string exe) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Browsers[Path.GetFileName(exe)]);

    public static SessionSnapshot? Load(string file)
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<SessionSnapshot>(File.ReadAllText(file), Json) : null; }
        catch (Exception ex) { Log.Write($"Could not read {Path.GetFileName(file)}: {ex.Message}"); return null; }
    }

    public static void Save(string file, SessionSnapshot snapshot)
    {
        // Written beside the target and moved over it, so a restart mid-write cannot leave half a file.
        var temp = file + ".new";
        File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, Json));
        File.Move(temp, file, overwrite: true);
    }

    // ---- taking the snapshot ----

    public static SessionSnapshot Capture(Settings settings)
    {
        var snapshot = new SessionSnapshot { Taken = DateTime.Now, Boot = BootTime() };
        var apps = new Dictionary<string, OpenApp>(StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<int, string?>();
        var profileNames = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var idUnknown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var w in Native.AppWindows())
        {
            if (!paths.TryGetValue(w.Pid, out var exe)) paths[w.Pid] = exe = Native.ProcessPath(w.Pid);
            if (exe is null || !Reopenable(exe, settings)) continue;
            if (!apps.TryGetValue(exe, out var app))
            {
                apps[exe] = app = new OpenApp { Name = FriendlyName(exe), Exe = exe };
                snapshot.Apps.Add(app);
            }

            var window = new OpenWindow
            {
                Title = w.Title.Length > 80 ? w.Title[..80] : w.Title,
                Screen = Screen.FromRectangle(w.Bounds).DeviceName,
                X = w.Bounds.X, Y = w.Bounds.Y, W = w.Bounds.Width, H = w.Bounds.Height,
                State = w.State,
            };
            app.Windows.Add(window);
            if (!IsBrowser(exe)) continue;

            app.Profiles ??= new();
            if (!profileNames.TryGetValue(exe, out var known))
                profileNames[exe] = known = ProfileNames(UsualUserData(exe));
            string appId = Native.AppUserModelId(w.Handle);
            if (appId.Length == 0) { idUnknown.Add(exe); continue; }
            if (ProfileDir(appId, known) is not { } dir) continue;   // a web-app window, or another data folder
            window.Profile = dir;
            if (!app.Profiles.Any(p => p.Dir == dir))
                app.Profiles.Add(new BrowserProfile { Dir = dir, Name = known.GetValueOrDefault(dir, dir), AppId = appId });
        }

        foreach (var app in snapshot.Apps.Where(a => a.Profiles is { Count: 0 }).ToList())
        {
            // Windows would not say which profile the windows belong to: go by the browser's own list.
            if (idUnknown.Contains(app.Exe))
                foreach (var dir in LastActiveProfiles(UsualUserData(app.Exe)))
                    app.Profiles!.Add(new BrowserProfile { Dir = dir, Name = profileNames[app.Exe].GetValueOrDefault(dir, dir) });
            if (app.Profiles!.Count == 0) snapshot.Apps.Remove(app);
        }
        return snapshot;
    }

    /// <summary>Apps Warden should not start by itself: Windows' own, Store apps (they have their own
    /// start-up handling), installers running from a temp folder, Warden, known helpers, and anything on
    /// the skip list.</summary>
    static bool Reopenable(string exe, Settings settings)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        if (exe.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) return false;
        if (exe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return false;
        if (exe.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(exe, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return false;
        string file = Path.GetFileName(exe);
        return !Helpers.Contains(file) && !settings.ReopenSkip.Contains(file, StringComparer.OrdinalIgnoreCase);
    }

    static string FriendlyName(string exe)
    {
        lock (Names)
        {
            if (Names.TryGetValue(exe, out var name)) return name;
            try { name = FileVersionInfo.GetVersionInfo(exe).FileDescription?.Trim(); } catch { name = null; }
            if (string.IsNullOrEmpty(name)) name = Path.GetFileNameWithoutExtension(exe);
            return Names[exe] = name;
        }
    }

    /// <summary>"Chrome" is the Default profile; "Chrome.UserData.Profile2" is the folder "Profile 2".</summary>
    static string? ProfileDir(string appId, Dictionary<string, string> known)
    {
        if (!appId.Contains('.')) return "Default";
        int at = appId.IndexOf(UsualDataMarker, StringComparison.Ordinal);
        if (at < 0) return null;
        string key = appId[(at + UsualDataMarker.Length)..];
        foreach (var dir in known.Keys)
            if (string.Equals(dir.Replace(" ", ""), key, StringComparison.OrdinalIgnoreCase)) return dir;
        var m = Regex.Match(key, @"^Profile(\d+)$");
        return m.Success ? $"Profile {m.Groups[1].Value}" : null;
    }

    static JsonDocument? ReadJson(string file)
    {
        try
        {
            // The browser may be writing the file: share it fully.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonDocument.Parse(stream);
        }
        catch { return null; }
    }

    static Dictionary<string, string> ProfileNames(string userData)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = ReadJson(Path.Combine(userData, "Local State"));
        if (doc is not null && doc.RootElement.TryGetProperty("profile", out var profile)
            && profile.TryGetProperty("info_cache", out var cache) && cache.ValueKind == JsonValueKind.Object)
            foreach (var p in cache.EnumerateObject())
                names[p.Name] = p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("name", out var n)
                    && n.GetString() is { Length: > 0 } s ? s : p.Name;
        return names;
    }

    static List<string> LastActiveProfiles(string userData)
    {
        var dirs = new List<string>();
        using var doc = ReadJson(Path.Combine(userData, "Local State"));
        if (doc is not null && doc.RootElement.TryGetProperty("profile", out var profile)
            && profile.TryGetProperty("last_active_profiles", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var d in list.EnumerateArray())
                if (d.GetString() is { Length: > 0 } s) dirs.Add(s);
        return dirs;
    }

    /// <summary>Whether the profile's "On startup" setting is "Continue where you left off". Null: could not tell.</summary>
    static bool? ContinuesWhereLeftOff(string userData, string dir)
    {
        bool read = false;
        foreach (var file in new[] { "Secure Preferences", "Preferences" })
        {
            using var doc = ReadJson(Path.Combine(userData, dir, file));
            if (doc is null) continue;
            read = true;
            if (doc.RootElement.TryGetProperty("session", out var session)
                && session.TryGetProperty("restore_on_startup", out var v) && v.TryGetInt32(out int mode))
                return mode == 1;
        }
        return read ? false : null;   // never set means the browser's default, which is a new tab
    }

    // ---- opening it all again ----

    /// <param name="planOnly">Start nothing: say what a restart would reopen, as if nothing were running.</param>
    public static ReopenResult Reopen(SessionSnapshot snapshot, Settings settings, bool planOnly)
    {
        var result = new ReopenResult();
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var openIds = new HashSet<string>(StringComparer.Ordinal);
        var withWindows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pickers = new List<(string Exe, IntPtr Handle, bool UsualData)>();
        if (!planOnly)
        {
            running = Native.RunningExes();
            foreach (var w in Native.AppWindows())
            {
                if (Native.ProcessPath(w.Pid) is not { } exe || !IsBrowser(exe)) continue;
                string id = Native.AppUserModelId(w.Handle);
                if (id.EndsWith(PickerSuffix, StringComparison.Ordinal))
                {
                    pickers.Add((exe, w.Handle, id.Contains(UsualDataMarker, StringComparison.Ordinal)));
                    continue;
                }
                withWindows.Add(exe);
                if (id.Length > 0) openIds.Add(id);
            }
        }

        foreach (var app in snapshot.Apps.OrderBy(a => a.Profiles is null))   // browsers first: they take longest
        {
            if (!File.Exists(app.Exe)) { result.Skipped.Add($"{app.Name}: {app.Exe} is no longer there"); continue; }
            if (!Reopenable(app.Exe, settings)) { result.Skipped.Add($"{app.Name}: on the skip list"); continue; }

            if (app.Profiles is null)
            {
                if (running.Contains(app.Exe)) { result.Skipped.Add($"{app.Name}: already running"); continue; }
                string windows = app.Windows.Count == 1 ? "1 window" : $"{app.Windows.Count} windows";
                if (planOnly || Start(app, "", result)) result.Opened.Add($"{app.Name} (had {windows})");
                if (!planOnly) Thread.Sleep(1500);
                continue;
            }

            string userData = app.UserData ?? UsualUserData(app.Exe);
            // A browser honours the restore switch only on its first launch, and after a restart it has usually
            // started itself by the time Warden gets here: a plan does not count on being first.
            bool first = !planOnly && !running.Contains(app.Exe);
            var withoutTabs = new List<string>();
            var missing = new List<BrowserProfile>();
            foreach (var profile in app.Profiles)
            {
                string label = $"{app.Name}, profile \"{profile.Name}\"";
                bool open = profile.AppId is { } id ? openIds.Contains(id) : withWindows.Contains(app.Exe);
                if (open) result.Skipped.Add($"{label}: already open");
                else if (!Directory.Exists(Path.Combine(userData, profile.Dir))) result.Skipped.Add($"{label}: that profile is gone");
                else missing.Add(profile);
            }

            // At sign-in the browser may have put up its "who is using this?" window. Opening a profile while
            // that is up leaves an extra empty window behind, so it is closed first.
            var inTheWay = pickers.Where(p => p.UsualData == (app.UserData is null)
                && string.Equals(p.Exe, app.Exe, StringComparison.OrdinalIgnoreCase)).ToList();
            if (missing.Count > 0 && inTheWay.Count > 0)
            {
                foreach (var p in inTheWay) Native.CloseWindow(p.Handle);
                Log.Write($"Closed {app.Name}'s profile picker before opening its profiles");
                Thread.Sleep(3000);
                first = !Native.RunningExes().Contains(app.Exe);
            }

            foreach (var profile in missing)
            {
                string label = $"{app.Name}, profile \"{profile.Name}\"";

                string args = $"--profile-directory=\"{profile.Dir}\" --restore-last-session";
                if (app.UserData is not null) args = $"--user-data-dir=\"{app.UserData}\" " + args;
                bool tabsReturn = first || ContinuesWhereLeftOff(userData, profile.Dir) != false;
                if (planOnly || Start(app, args, result))
                {
                    result.Opened.Add(label);
                    if (!tabsReturn) withoutTabs.Add($"\"{profile.Name}\"");
                }
                first = false;
                if (!planOnly) Thread.Sleep(5000);   // let the browser get going before the next profile
            }
            if (withoutTabs.Count > 0)
                result.Notes.Add($"{app.Name} {(withoutTabs.Count == 1 ? "profile" : "profiles")} " +
                    $"{string.Join(", ", withoutTabs)} open without their tabs until \"Continue where you left off\" " +
                    "is chosen under On startup in that profile's settings.");
        }
        return result;
    }

    static bool Start(OpenApp app, string args, ReopenResult result)
    {
        try
        {
            var psi = new ProcessStartInfo(app.Exe, args)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(app.Exe)!,
            };
            // Set when Warden itself was started from an Electron app's terminal; VS Code will not open with it.
            psi.Environment.Remove("ELECTRON_RUN_AS_NODE");
            using var p = Process.Start(psi);
            Log.Write($"Reopened {app.Name}{(args.Length > 0 ? " " + args : "")}");
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 740)   // ERROR_ELEVATION_REQUIRED
        {
            result.Skipped.Add($"{app.Name}: needs admin rights, so it is yours to start");
        }
        catch (Exception ex)
        {
            result.Skipped.Add($"{app.Name}: would not start ({ex.Message})");
        }
        Log.Write($"Could not reopen {app.Name} ({app.Exe})");
        return false;
    }
}

/// <summary>Keeps the list of open apps on disk, and knows when the last one came from before a restart.</summary>
sealed class SessionKeeper : IDisposable
{
    public static string LiveFile => Path.Combine(Paths.Root, "session.json");
    public static string BeforeFile => Path.Combine(Paths.Root, "session-before-restart.json");

    readonly Settings _settings;
    readonly object _gate = new();
    readonly System.Threading.Timer _timer;
    SessionSnapshot? _latest, _previous;
    DateTime _quietUntil = DateTime.MinValue;
    int _busy;

    /// <summary>What was open when the last Windows session ended, while it has not been reopened.</summary>
    public SessionSnapshot? Pending { get; private set; }

    public SessionKeeper(Settings settings)
    {
        _settings = settings;
        try
        {
            // A list left behind by an earlier Windows session is what "before the restart" means.
            var left = Session.Load(LiveFile);
            if (left is not null && (left.Ended || Math.Abs((left.Boot - Session.BootTime()).TotalMinutes) > 2))
                File.Move(LiveFile, BeforeFile, overwrite: true);
            if (Session.Load(BeforeFile) is { Reopened: null } before && (DateTime.Now - before.Taken).TotalDays < 30)
                Pending = before;
        }
        catch (Exception ex) { Log.Write($"Session list: {ex.Message}"); }
        _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    // Until the old apps are back, the list would only say "nothing is open": leave it unwritten, so a second
    // restart straight after the first still knows what to reopen.
    bool Waiting => Pending is not null && _settings.ReopenAfterRestart;

    void Tick()
    {
        if (Waiting || Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var snapshot = Session.Capture(_settings);
            lock (_gate)
            {
                if (DateTime.Now < _quietUntil) return;
                _previous = _latest;
                _latest = snapshot;
                Session.Save(LiveFile, snapshot);
            }
        }
        catch (Exception ex) { Log.Write($"Session list failed: {ex.Message}"); }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    /// <summary>Windows is shutting down, restarting or signing out. Apps may already be closing, so this keeps
    /// a list from a moment ago instead of looking again.</summary>
    public void SessionEnding()
    {
        try
        {
            lock (_gate)
            {
                if (Waiting) return;
                var keep = _latest is not null && _previous is not null
                    && (DateTime.Now - _latest.Taken).TotalSeconds < 15 ? _previous : _latest;
                keep ??= Session.Load(LiveFile);
                if (keep is null) return;
                keep.Ended = true;
                Session.Save(LiveFile, keep);
                _quietUntil = DateTime.Now.AddMinutes(3);   // if the shutdown is called off, carry on after that
                Log.Write($"Windows session ending: kept the list of {keep.Apps.Count} open apps");
            }
        }
        catch (Exception ex) { Log.Write($"Session list at shutdown: {ex.Message}"); }
    }

    public void MarkReopened()
    {
        lock (_gate)
        {
            try
            {
                if (Session.Load(BeforeFile) is { } before)
                {
                    before.Reopened = DateTime.Now;
                    Session.Save(BeforeFile, before);
                }
            }
            catch (Exception ex) { Log.Write($"Session list: {ex.Message}"); }
            Pending = null;
        }
    }

    public void Dispose() => _timer.Dispose();
}

/// <summary>The few choices Warden keeps, in settings.json beside the log.</summary>
sealed class Settings
{
    public bool ReopenAfterRestart { get; set; } = true;
    /// <summary>Exe names Warden should never reopen, for example "steam.exe".</summary>
    public List<string> ReopenSkip { get; set; } = new();

    static string FilePath => Path.Combine(Paths.Root, "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static Settings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new(); }
        catch (Exception ex) { Log.Write($"Could not read settings.json: {ex.Message}"); }
        return new();
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json)); }
        catch (Exception ex) { Log.Write($"Could not save settings.json: {ex.Message}"); }
    }
}
